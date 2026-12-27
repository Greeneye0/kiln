// SPDX-License-Identifier: MIT
// Host runtime tests for native/services/creature_control/flight.cpp linked against the real broker
// (registry.cpp, lease.cpp, quarantine.cpp, mover.cpp) and kiln::gate::functions::world::currentEntityId.
#include <algorithm>
#include <array>
#include <atomic>
#include <bit>
#include <cassert>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <functional>
#include <map>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

#include "flight_gate.h"
#include "flight_landing.h"
#include "flight_math.h"
#include "flight_momentum.h"
#include "flight_profiles.h"
#include "game_functions/creatureFlight.g.h"
#include "game_functions/rules.g.h"
#include "game_functions/world.g.h"
#include "ground_jump.h"
#include "ground_pivot.h"
#include "internal.h"
#include "services/kiln_attachments.h"
#include "services/kiln_caps.h"
#include "services/kiln_gate_functions.h"
#include "services/kiln_queries.h"
#include "services/kiln_registry_declared.h"
#include "services/kiln_world.h"
#include "../../creatures/kiln_creatures_internal.h"
#include "../../world/kiln_world_airborne_internal.h"

namespace kcc {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 77;
Broker* g_broker = nullptr;
Layout g_layout{};

static bool g_world_stopping_flag = false;
static_assert(kFlightUnderLedger);
static FlightGate g_flight_gate;
static bool g_ledger_ready, g_lab_session;
static int g_ready_calls, g_lab_calls;
static KilnResult KILN_CALL ledger_ready(char*, size_t) {
    ++g_ready_calls;
    return g_ledger_ready ? KILN_OK : KILN_ERR_UNAVAILABLE;
}
static const KilnWorldLifetimeInternalApi ledger{{}, ledger_ready, nullptr, nullptr, nullptr};
static bool lab_available() { ++g_lab_calls; return g_lab_session; }
static void refresh_gates() { g_flight_gate.refresh(&ledger, false, lab_available); }
static bool g_ground_covered = true;
static uint32_t g_last_ground_cap = KILN_CAP_REASON_SESSION;
static uint32_t g_last_jump_cap = KILN_CAP_REASON_SESSION;
static uint32_t g_last_flight_cap = KILN_CAP_REASON_NONE;
static uint32_t g_last_landing_cap = KILN_CAP_REASON_NONE;
static uint32_t g_last_profiles_cap = KILN_CAP_REASON_NONE;
static uint32_t g_last_ridden_cap = KILN_CAP_REASON_SESSION;
static std::string g_last_ridden_text, g_last_landing_text;
static uint32_t g_last_body_cap = KILN_CAP_REASON_SESSION;

static std::vector<std::string> g_log;  // what the service said, a line each
void logf(int32_t, const char* fmt, ...) {
    char line[512];
    va_list args;
    va_start(args, fmt);
    std::vsnprintf(line, sizeof line, fmt, args);
    va_end(args);
    g_log.emplace_back(line);
}
bool on_tick() { return true; }
bool ground_lifetime_ready() { return g_ground_covered; }
bool world_stopping(uint64_t) { return g_world_stopping_flag; }
bool flight_runtime_allowed() { return g_flight_gate.scripted(); }
void flight_report(uint32_t reason, const std::string&) { g_last_flight_cap = reason; }
void landing_report(uint32_t reason, const std::string& why) { g_last_landing_cap = reason; g_last_landing_text = why; }
void ridden_report(uint32_t reason, const std::string& why) { g_last_ridden_cap = reason; g_last_ridden_text = why; }
void flight_body_report(uint32_t reason, const std::string&) { g_last_body_cap = reason; }
void flight_profiles_report(uint32_t reason, const std::string&) { g_last_profiles_cap = reason; }
}  // namespace kcc

namespace {

using namespace kcc;
namespace fly = kiln::gate::functions::creatureFlight::flyingStep;

int g_pass = 0, g_fail = 0;
#define CHECK(expr)                                                                                  \
    do {                                                                                             \
        if (expr) {                                                                                  \
            ++g_pass;                                                                                \
        } else {                                                                                     \
            ++g_fail;                                                                                \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #expr);                     \
        }                                                                                            \
    } while (0)

constexpr uint64_t kFlyingBit = uint64_t{1} << 39;
constexpr uint64_t kGroundedBit = uint64_t{1} << 0;
constexpr uint64_t kReadyBit = uint64_t{1} << 50;
constexpr uint64_t kDeadBit = uint64_t{1} << 7;
constexpr uint64_t kStepNs = kSecond / 60;
constexpr KilnOwner kOwner = 11, kOther = 13;
constexpr uintptr_t kActiveTarget = 0x140010000ULL;
constexpr uintptr_t kNeutralTarget = 0x140020000ULL;
constexpr int64_t kStorageOffset = 0x120;

// Rotations as CurrentTransform.orientation holds them (x, y, z, w), +Y up; a body looks along its local +Z.
struct Quat {
    float x = 0, y = 0, z = 0, w = 1;
};
Quat mul(const Quat& a, const Quat& b) {
    return {a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y, a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
            a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w, a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z};
}
Quat about(float x, float y, float z, double degrees) {
    const double half = degrees * 3.14159265358979323846 / 360;
    const float s = static_cast<float>(std::sin(half));
    return {x * s, y * s, z * s, static_cast<float>(std::cos(half))};
}
// Heading about +Y, then the nose (positive: down), then the roll.
Quat turned(double heading, double nose, double roll) {
    return mul(mul(about(0, 1, 0, heading), about(1, 0, 0, nose)), about(0, 0, 1, roll));
}
double degrees_between(const Quat& a, const Quat& b) {
    const Quat d = mul(Quat{-a.x, -a.y, -a.z, a.w}, b);  // atan2: an acos of the dot is blind near zero
    return 360 / 3.14159265358979323846 * std::atan2(std::hypot(d.x, d.y, d.z), std::abs(d.w));
}
double heading_of(const Quat& q) {
    const Quat f = mul(mul(q, Quat{0, 0, 1, 0}), Quat{-q.x, -q.y, -q.z, q.w});
    return std::atan2(f.x, f.z) * 180 / 3.14159265358979323846;
}

struct FakeEntity {
    bool exists = true;
    bool has_flying = true;
    bool has_dynamic = true;
    uint32_t input_size = g_layout.input_size;
    bool has_velocity = true;
    bool has_movement = true;
    bool has_collider = true;
    bool has_collider_config = true;
    bool has_transform = true;
    bool steering = true;
    bool enemy_ai = true;
    int ai_off = 0;
    uint32_t incarnation = 1;

    KilnVec3 position{0, 10, 0};
    FlightVector velocity{};
    FlightVector scale{1, 1, 1};
    float collider_width = 0.6f;
    float collider_height = 1.8f;
    float step_voxels = 0.6f, step_props = 0.35f;  // MovementColliderConfig.maxStepHeight*
    float sliding_angle = -1;                      // SlopeConfig.slidingAngle, degrees; below 0: no SlopeConfig
    bool collider_world_ready = true;
    bool collider_enabled = true;
    bool collider_result_set = true;
    float collider_ground_distance = 0.05f;
    bool collider_hit = false;  // MovementCollider.results: the last step ran into something, and which way it pushed
    FlightVector collider_normal{};
    float max_acceleration = 12.0f;
    float run_speed = 9.0f;
    float own_run_speed = 0;  // kiln.creatures holds a speed change on it: the run speed from before (0: none is held)
    uint64_t actor_flags = kReadyBit | kFlyingBit;
    bool action_active = false;
    bool touchdown_sequence = false;  // Flying.stopFlyingSequence is set
    uint8_t moves = 0;                // DynamicLocomotion.state: 2 falling, 9 swimming, 10 diving

    std::vector<uint8_t> steering_bytes;
    std::array<uint8_t, 456> input_bytes{};
    std::array<uint8_t, 0xc00> actor_bytes{};
    std::array<uint8_t, 176> flying_bytes{};
    std::array<uint8_t, 32> dynamic_bytes{};
    std::array<uint8_t, 456> locomotion_bytes{};
    std::array<uint8_t, 80> movement_bytes{};
    std::array<uint8_t, 96> collider_bytes{};
    std::array<uint8_t, 16> collider_config_bytes{};
    std::array<uint8_t, 32> slope_bytes{};
    std::array<uint8_t, 64> transform_bytes{};
    Quat orientation{};

    void sync_buffers() {
        actor_bytes.fill(0);
        std::memcpy(actor_bytes.data() + g_layout.actor_state, &actor_flags, sizeof actor_flags);
        actor_bytes[g_layout.actor_play_state] = action_active ? (1u << g_layout.bit_active) : 0u;

        flying_bytes.fill(0);
        std::memcpy(flying_bytes.data(), &max_acceleration, sizeof max_acceleration);
        if (touchdown_sequence) flying_bytes[20] = 1;

        locomotion_bytes[g_layout.locomotion_state] = moves;

        movement_bytes.fill(0);
        constexpr uint32_t kRunOffset = 8 + 4 * sizeof(float);
        std::memcpy(movement_bytes.data() + kRunOffset, &run_speed, sizeof run_speed);

        collider_bytes.fill(0);
        collider_bytes[g_layout.collider_world_ready] = collider_world_ready ? 1u : 0u;
        collider_bytes[g_layout.collider_enabled] = collider_enabled ? 1u : 0u;
        collider_bytes[g_layout.collider_result_set] = collider_result_set ? 1u : 0u;
        std::memcpy(collider_bytes.data() + g_layout.collider_ground_distance, &collider_ground_distance, sizeof collider_ground_distance);
        collider_bytes[g_layout.has_hit] = collider_hit ? 1u : 0u;
        std::memcpy(collider_bytes.data() + g_layout.hit_normal, &collider_normal, sizeof collider_normal);

        collider_config_bytes.fill(0);
        std::memcpy(collider_config_bytes.data(), &collider_width, sizeof collider_width);
        std::memcpy(collider_config_bytes.data() + 4, &collider_height, sizeof collider_height);
        std::memcpy(collider_config_bytes.data() + 8, &step_voxels, sizeof step_voxels);
        std::memcpy(collider_config_bytes.data() + 12, &step_props, sizeof step_props);

        slope_bytes.fill(0);
        std::memcpy(slope_bytes.data() + 4, &sliding_angle, sizeof sliding_angle);

        transform_bytes.fill(0);
        std::memcpy(transform_bytes.data() + 24, &orientation, sizeof orientation);
        std::memcpy(transform_bytes.data() + g_layout.transform_scale, &scale, sizeof scale);
    }

    FlightVector read_input_world_move() const {
        FlightVector v{};
        std::memcpy(&v, input_bytes.data() + g_layout.input_world_move, sizeof v);
        return v;
    }
};

struct EmittedEvent {
    std::string name;
    KilnEntity target = 0;
};

struct Harness;
Harness* g_h = nullptr;

class HarnessGame final : public Game {
public:
    BodyRead read(KilnEntity e) override;
    bool steering_bytes(KilnEntity e, std::vector<uint8_t>* out) override;
    KilnResult ai_layer(KilnEntity e, bool off) override;
    int ai_enabled(KilnEntity e) override;
    uint32_t give_movement(KilnEntity) override { return 0; }
    bool destroy(KilnEntity e) override;
    bool entity_counter(uint32_t* out) override {
        *out = 10000;
        return true;
    }
    void log(int32_t, const std::string&) override {}
};

struct Harness {
    HarnessGame game;
    Broker broker{&game};
    std::map<KilnEntity, FakeEntity> entities;

    alignas(16) uint8_t world_mem[0x400]{};
    bool world_active = true;
    uint32_t program_state_val = KILN_PROGRAM_ACTIVE;
    uint32_t program_engine_id = 20;
    KilnProgramEachFn program_each = nullptr;
    KilnProgramEachFn ground_each = nullptr;  // the ground drive program, when a test registers it beside flight's
    void* ground_user = nullptr;
    void* program_user = nullptr;
    uint32_t events_out_count = 0;
    std::vector<EmittedEvent> emitted;
    bool fail_program_emit = false;
    bool fail_input_write = false;
    bool fail_slot = false;
    uint32_t world_caps = KILN_WORLD_CAP_MULTI_EVENTS | KILN_WORLD_CAP_WRITE_OTHER;
    std::string_view missing_hash;

    // Queries state
    bool voxel_hit = true;
    double floor_y = 0.0;
    bool force_floor_override = false;
    double column_floor_y = 0.0;
    bool volume_clear = true;
    uint32_t volume_written = 3;
    KilnEntity last_volume_excluded = 0;
    KilnVec3 last_volume_half_extents{}, last_volume_center{};
    double cell_surface = -1e9;  // the voxel surface: a box that reaches into its 0.5 m cell isn't certain
    std::vector<KilnEntity> last_volume_exclusions;
    const char* volume_reason = nullptr;  // set: the answer isn't ok, for this reason
    uint32_t game_reads = 0;  // components, rays and world bounds the service asked for
    uint32_t volume_calls = 0;
    bool volume_quota = false;  // one answer a step for everybody, as the real query
    uint64_t volume_step = 0;
    std::map<KilnOwner, bool> over_budget;  // owners whose queries are all refused for their frame budget
    std::function<bool(double x, double z, double* y)> floor_at;  // set: the terrain, instead of floor_y
    const char* ray_reason = nullptr;                             // set: rays answer not ok, for this reason
    bool bounds_known = false;  // kiln.queries playable_bounds: x and z from 0 to 1000 when set
    bool water_wet = false, water_ok = true;
    KilnResult water_rc = KILN_OK;
    uint32_t water_calls = 0;
    std::function<bool(double x, double y, double z)> wet_at;  // set: where the water is, instead of water_wet
    bool solid_inside = false;  // a ray that starts below the ground hits at its own start, as the game's does
    // kiln.attachments: the flight controller's watch
    KilnAttachmentsApi attachments_api{};
    KilnAttachmentWatchFn watch_fn = nullptr;
    void* watch_user = nullptr;
    static KilnResult KILN_CALL attachments_watch(KilnOwner, KilnAttachmentWatchFn fn, void* user, KilnHandle* out) {
        g_h->watch_fn = fn;
        g_h->watch_user = user;
        *out = 900;
        return KILN_OK;
    }
    static KilnResult KILN_CALL attachments_unwatch(KilnOwner, KilnHandle) {
        g_h->watch_fn = nullptr;
        return KILN_OK;
    }
    void relation(uint32_t phase, KilnHandle handle, KilnEntity parent, KilnEntity child) {
        CHECK(watch_fn != nullptr);
        if (!watch_fn) return;
        KilnAttachmentState st{};
        st.size = sizeof st;
        st.handle = handle;
        st.relation.parent.entity = parent;
        st.relation.child.entity = child;
        watch_fn(phase, &st, watch_user);
    }

    // Profiles state
    std::string profiles_json =
        R"({"staged":true,"entries":{"kiln:hover":{"accelerationMultiplier":1.0},"kiln:momentum":{"accelerationMultiplier":1.5,"deceleration":2.0,"turnRate":90.0}}})";

    // GameFunctions state
    uint32_t current_entity_state = KILN_GF_STATE_RESOLVED;
    KilnResult current_entity_call_rc = KILN_OK;
    KilnEntity current_entity_result = 0;
    uint32_t current_entity_calls = 0;
    bool current_entity_null = false;
    bool lifetime_busy = false;

    struct StoreTap {
        KilnGameTapFn fn = nullptr;
        void* user = nullptr;
        KilnGameFuncDestroyFn destroy = nullptr;
        KilnGameFuncDisabledFn disabled = nullptr;
    };
    std::array<StoreTap, 2> taps{};
    bool refuse_neutral = false;
    // The movement step's places (flight_contact.cpp), and the game's sweep of a creature that follows them.
    bool feature_body = false;
    struct StepHook {
        uint32_t function, place;  // the phase, or the tap's index
        KilnGameFuncFn fn;
        KilnGameTapFn tap;
        void* user;
        KilnGameFuncDestroyFn destroy;
    };
    std::map<KilnHandle, StepHook> step_hooks;
    KilnHandle next_step_hook = 600;
    static KilnResult KILN_CALL subscribe(KilnOwner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn, void* user,
                                          KilnHandle* out) {
        *out = ++g_h->next_step_hook;
        g_h->step_hooks[*out] = {desc->func_id, desc->phase, fn, nullptr, user, desc->destroy_user};
        return KILN_OK;
    }
    struct Swept {
        bool stock = true;        // the step ran with the template's config
        float width = 0, height = 0;
        float radius = 0, axis = 0;  // what the search is given
        Quat rotation{};
    };
    Swept sweep(KilnEntity e) {
        FakeEntity& ent = entities.at(e);
        ent.sync_buffers();
        uintptr_t storage_ptr = reinterpret_cast<uintptr_t>(world_mem) + kStorageOffset;
        uintptr_t job = reinterpret_cast<uintptr_t>(&storage_ptr);  // the step's context begins with its job
        current_entity_result = e;
        float config[8]{ent.collider_width, ent.collider_height, ent.step_voxels, ent.step_props};
        const void* row[2]{nullptr, config};
        void* slots[2]{ent.actor_bytes.data(), nullptr};
        uint64_t stack[5]{reinterpret_cast<uint64_t>(row), reinterpret_cast<uint64_t>(slots)};
        KilnCallFrame frame{};
        frame.gpr[0] = reinterpret_cast<uintptr_t>(&job);
        frame.stack = stack;
        KilnGameFuncCall call{};
        call.size = sizeof call;
        call.frame = &frame;
        namespace step = kiln::gate::functions::rules::resolveActorCollider;
        namespace body = kiln::gate::functions::creatureFlight::bodySweep;
        const auto run = [&](uint32_t phase) {
            for (const auto& [h, hook] : step_hooks)
                if (hook.fn && hook.function == step::kStableId && hook.place == phase) hook.fn(&call, hook.user);
        };
        run(KILN_GF_PHASE_BEFORE);
        const auto* used = static_cast<const float*>(reinterpret_cast<const void* const*>(stack[0])[1]);
        Swept out;
        out.stock = used == config;
        out.width = used[0], out.height = used[1];
        alignas(16) uint8_t sweep_frame[0x1c60]{};
        alignas(16) float shape[12]{};
        shape[6] = std::max(used[2], 0.1f);  // where it begins above the feet, as the game's builder says it
        shape[4] = used[0] - 0.005f, shape[5] = std::max(used[1] - 0.005f - shape[6], 0.25f);
        shape[1] = shape[6] + shape[5] / 2 - 0.005f;
        out.radius = shape[4] / 2, out.axis = shape[5] - shape[4];
        const float foot[3]{0, shape[1] - shape[5] / 2 + out.radius, 0};
        const auto put = [&](int at, const auto& value) { std::memcpy(sweep_frame + at, &value, sizeof value); };
        put(0x48, foot), put(0x54, Quat{}), put(0x90, out.radius), put(0x94, out.axis), put(0x150, Quat{}), put(0x170, Quat{});
        KilnRegisters regs{};
        regs.rbp = reinterpret_cast<uintptr_t>(sweep_frame);
        regs.r15 = reinterpret_cast<uintptr_t>(shape);
        for (const auto& [h, hook] : step_hooks)
            if (hook.tap && hook.function == body::kStableId) hook.tap(&regs, 0, hook.user);
        std::memcpy(&out.radius, sweep_frame + 0x90, 4);
        std::memcpy(&out.axis, sweep_frame + 0x94, 4);
        std::memcpy(&out.rotation, sweep_frame + 0x150, sizeof out.rotation);
        run(KILN_GF_PHASE_AFTER);
        return out;
    }

    // Feature / symbol toggles
    bool feature_voxel_ray = true;
    bool feature_velocity_stores = true;
    std::string_view missing_landing_feature;
    uintptr_t sym_active = kActiveTarget;
    uintptr_t sym_neutral = kNeutralTarget;
    bool caps_held_landing = false;
    bool caps_held_profiles = false;
    std::string_view unavailable_cap;

    uint64_t epoch = 1;
    uint64_t step = 0;
    uint64_t sim_ns = 0;
    uint32_t broker_program_id = 10;

    KilnApi api{};
    KilnWorldApi world_api{};
    KilnQueriesApi queries_api{};
    KilnRegistryDeclaredApi profiles_api{};
    KilnCapsApi caps_api{};
    KilnGateFunctionsApi gf_api{};

    // kiln.world: the in-air notes and riding switches (kiln.internal.world.airborne), and its lifetime ledger
    struct AirNote {
        KilnEntity body;
        uint32_t incarnation, in_air;
    };
    std::vector<AirNote> air;
    uint32_t riding_bits = KILN_WORLD_RIDING_CARRY | KILN_WORLD_RIDING_FLIGHT;
    bool airborne_published = true;
    KilnWorldAirborneInternalApi airborne_api{};
    KilnWorldLifetimeInternalApi lifetime_api{};

    static KilnResult KILN_CALL air_set(KilnEntity body, uint32_t incarnation, uint32_t in_air) {
        CHECK(body && incarnation && in_air <= 1);
        g_h->air.push_back({body, incarnation, in_air});
        return KILN_OK;
    }
    static uint32_t KILN_CALL air_riding() { return g_h->riding_bits; }
    static KilnResult KILN_CALL lifetime_current(KilnEntity e, uint32_t* incarnation) {
        if (!g_ledger_ready) return KILN_ERR_UNAVAILABLE;
        const auto it = g_h->entities.find(e);
        if (it == g_h->entities.end() || !it->second.exists) return KILN_ERR_NOT_FOUND;
        *incarnation = it->second.incarnation;
        return KILN_OK;
    }

    static int32_t KILN_CALL lifetime_same(KilnEntity e, uint32_t incarnation) {
        if (!g_ledger_ready || g_h->lifetime_busy) return 0;
        auto it = g_h->entities.find(e);
        return it != g_h->entities.end() && it->second.exists && it->second.incarnation &&
                       it->second.incarnation == incarnation
                   ? 1
                   : 0;
    }

    static bool is_str(KilnStr s, std::string_view lit) {
        return s.ptr && s.len == lit.size() && std::memcmp(s.ptr, lit.data(), lit.size()) == 0;
    }

    KilnCreaturesInternalApi creatures_api{};
    static KilnResult KILN_CALL own_run(KilnEntity e, float* out) {
        const auto it = g_h->entities.find(e);
        if (it == g_h->entities.end() || !(it->second.own_run_speed > 0)) return KILN_ERR_NOT_FOUND;
        *out = it->second.own_run_speed;
        return KILN_OK;
    }

    static const void* KILN_CALL api_service(KilnStr name, uint32_t) {
        if (is_str(name, KILN_CREATURES_INTERNAL_SERVICE)) return &g_h->creatures_api;
        if (is_str(name, KILN_QUERIES_SERVICE)) return &g_h->queries_api;
        if (is_str(name, KILN_ATTACHMENTS_SERVICE)) return &g_h->attachments_api;
        if (is_str(name, KILN_REGISTRY_DECLARED_SERVICE)) return &g_h->profiles_api;
        if (is_str(name, KILN_CAPS_SERVICE)) return &g_h->caps_api;
        if (is_str(name, KILN_GATE_FUNCTIONS_SERVICE)) return &g_h->gf_api;
        if (is_str(name, KILN_WORLD_AIRBORNE_INTERNAL_SERVICE))
            return g_h->airborne_published ? &g_h->airborne_api : nullptr;
        if (is_str(name, KILN_WORLD_LIFETIME_INTERNAL_SERVICE)) return &g_h->lifetime_api;
        return nullptr;
    }
    static bool KILN_CALL api_feature(KilnStr name) {
        if (is_str(name, "qualified/queries.collider_volume") ||
            is_str(name, "qualified/queries.collider_residency") ||
            is_str(name, "qualified/queries.collider_registration"))
            return !is_str(name, g_h->missing_landing_feature);
        if (is_str(name, "queries.voxel_ray")) return g_h->feature_voxel_ray;
        if (is_str(name, "creature_flight.velocity_stores")) return g_h->feature_velocity_stores;
        if (is_str(name, "creature_flight.body_sweep")) return g_h->feature_body;
        return false;
    }
    static KilnResult KILN_CALL api_constant(KilnStr name, int64_t* out) {
        if (is_str(name, "world.storage")) {
            *out = kStorageOffset;
            return KILN_OK;
        }
        static constexpr std::pair<std::string_view, int64_t> kSweep[] = {
            {"creature-flight/sweep.capsule", 0x40}, {"creature-flight/sweep.poses", 0x140},
            {"creature-flight/capsule.offset", 8}, {"creature-flight/capsule.rotation", 0x14},
            {"creature-flight/capsule.radius", 0x50}, {"creature-flight/capsule.length", 0x54},
            {"creature-flight/pose.rotation", 0x10}, {"creature-flight/pose.bytes", 0x20},
            {"creature-flight/shape.width", 0x10}, {"creature-flight/shape.height", 0x14}, {"creature-flight/shape.bytes", 40},
        };
        for (const auto& [constant, value] : kSweep)
            if (is_str(name, constant)) return *out = value, KILN_OK;
        return KILN_ERR_NOT_FOUND;
    }
    static uintptr_t KILN_CALL api_world(uint32_t kind) {
        return kind == KILN_WORLD_SERVER && g_h->world_active ? reinterpret_cast<uintptr_t>(g_h->world_mem) : 0;
    }

    static uint32_t KILN_CALL world_hash(KilnStr name) {
        if (is_str(name, g_h->missing_hash)) return 0;
        if (is_str(name, "Actor")) return 1;
        if (is_str(name, "Velocity")) return 2;
        if (is_str(name, "Flying")) return 3;
        if (is_str(name, "DynamicFlying")) return 4;
        if (is_str(name, "Movement")) return 5;
        if (is_str(name, "MovementColliderConfig")) return 6;
        if (is_str(name, "MovementCollider")) return 7;
        if (is_str(name, "CurrentTransform")) return 8;
        if (is_str(name, "ActorInput")) return 9;
        if (is_str(name, "SlopeConfig")) return 10;
        if (is_str(name, "DynamicLocomotion")) return 11;
        return 0;
    }
    static const void* KILN_CALL world_component(KilnEntity e, uint32_t h, uint32_t* size) {
        ++g_h->game_reads;
        auto it = g_h->entities.find(e);
        if (it == g_h->entities.end() || !it->second.exists) return nullptr;
        auto& ent = it->second;
        ent.sync_buffers();
        auto ret = [&](const void* p, uint32_t n) -> const void* {
            if (size) *size = n;
            return p;
        };
        switch (h) {
            case 1: return ret(ent.actor_bytes.data(), static_cast<uint32_t>(ent.actor_bytes.size()));
            case 2: return ent.has_velocity ? ret(&ent.velocity, sizeof ent.velocity) : nullptr;
            case 4: return ent.has_dynamic ? ret(ent.dynamic_bytes.data(), static_cast<uint32_t>(ent.dynamic_bytes.size())) : nullptr;
            case 5: return ent.has_movement ? ret(ent.movement_bytes.data(), static_cast<uint32_t>(ent.movement_bytes.size())) : nullptr;
            case 7: return ent.has_collider ? ret(ent.collider_bytes.data(), static_cast<uint32_t>(ent.collider_bytes.size())) : nullptr;
            case 8: return ent.has_transform ? ret(ent.transform_bytes.data(), static_cast<uint32_t>(ent.transform_bytes.size())) : nullptr;
            case 9: return ent.input_size ? ret(ent.input_bytes.data(), ent.input_size) : nullptr;
            case 10:
                return ent.sliding_angle >= 0 ? ret(ent.slope_bytes.data(), static_cast<uint32_t>(ent.slope_bytes.size())) : nullptr;
            case 11: return ret(ent.locomotion_bytes.data(), static_cast<uint32_t>(ent.locomotion_bytes.size()));
            default: return nullptr;
        }
    }
    static const void* KILN_CALL world_template_component(KilnEntity e, uint32_t h, uint32_t* size) {
        auto it = g_h->entities.find(e);
        if (it == g_h->entities.end() || !it->second.exists) return nullptr;
        auto& ent = it->second;
        ent.sync_buffers();
        auto ret = [&](const void* p, uint32_t n) -> const void* {
            if (size) *size = n;
            return p;
        };
        switch (h) {
            case 3: return ent.has_flying ? ret(ent.flying_bytes.data(), static_cast<uint32_t>(ent.flying_bytes.size())) : nullptr;
            case 6:
                return ent.has_collider_config
                           ? ret(ent.collider_config_bytes.data(), static_cast<uint32_t>(ent.collider_config_bytes.size()))
                           : nullptr;
            default: return nullptr;
        }
    }
    static KilnResult KILN_CALL world_position(KilnEntity e, KilnVec3* out) {
        auto it = g_h->entities.find(e);
        if (it == g_h->entities.end() || !it->second.exists) return KILN_ERR_NOT_FOUND;
        *out = it->second.position;
        return KILN_OK;
    }
    static KilnResult KILN_CALL world_register_program(KilnOwner, const KilnProgramDesc* d, KilnHandle* out) {
        if (is_str(d->name, "kiln_ground_drive")) {
            g_h->ground_each = d->each;
            g_h->ground_user = d->user;
            *out = 102;
            return KILN_OK;
        }
        g_h->program_each = d->each;
        g_h->program_user = d->user;
        g_h->events_out_count = d->events_out.count;
        *out = 101;
        return KILN_OK;
    }
    static int32_t KILN_CALL world_program_slot(KilnHandle, int32_t, KilnStr) { return g_h->fail_slot ? -1 : 0; }
    static KilnResult KILN_CALL unregister_program(KilnHandle program) {
        if (program == 102) {
            g_h->ground_each = nullptr;
            return KILN_OK;
        }
        CHECK(program == 101);
        g_h->program_each = nullptr;
        return KILN_OK;
    }
    static KilnResult KILN_CALL world_program_info(KilnHandle, KilnProgramInfo* out) {
        out->state = g_h->program_state_val;
        out->engine_id = g_h->program_engine_id;
        return KILN_OK;
    }
    static void* KILN_CALL world_write_other(KilnProgramCtx*, uint64_t, KilnEntity e, uint32_t* size) {
        auto it = g_h->entities.find(e);
        if (it == g_h->entities.end() || !it->second.exists) return nullptr;
        if (g_h->fail_input_write || !it->second.input_size) return nullptr;
        if (size) *size = it->second.input_size;
        return it->second.input_bytes.data();
    }
    static KilnResult KILN_CALL world_program_emit(KilnProgramCtx*, KilnStr event_name, const void* payload, uint32_t size) {
        if (g_h->fail_program_emit || size != 16) return KILN_ERR_UNAVAILABLE;
        KilnEntity target = 0;
        std::memcpy(&target, static_cast<const uint8_t*>(payload) + 8, sizeof target);
        g_h->emitted.push_back({std::string(event_name.ptr, event_name.len), target});
        return KILN_OK;
    }

    static KilnResult KILN_CALL queries_ray_voxels_by(KilnOwner, const KilnQueryRayRequest* req, KilnQueryRayResult* out) {
        ++g_h->game_reads;
        out->ok = 1;
        out->hit = 0;
        if (g_h->ray_reason) {
            out->ok = 0;
            out->reason = {g_h->ray_reason, std::strlen(g_h->ray_reason)};
            return KILN_OK;
        }
        if (!g_h->voxel_hit) return KILN_OK;
        double y = g_h->force_floor_override ? g_h->column_floor_y : g_h->floor_y;
        if (g_h->floor_at && !g_h->floor_at(req->from.x, req->from.z, &y)) return KILN_OK;
        if (g_h->solid_inside && y > req->from.y) y = req->from.y;
        if (y <= req->from.y && y >= req->to.y) {
            out->hit = 1;
            out->position = {req->from.x, y, req->from.z};
        }
        return KILN_OK;
    }
    static KilnResult KILN_CALL queries_placement_volume_by(KilnOwner owner, uint32_t, const KilnQueryEntityRequest* req,
                                                            const KilnEntity* excluded, uint32_t excluded_count,
                                                            uint32_t, KilnQueryEntityResult* out) {
        const char* busy = g_h->over_budget.contains(owner) ? "FrameBudget"
                           : g_h->volume_quota && g_h->volume_step == g_h->step ? "BudgetExceeded" : nullptr;
        if (busy) {
            *out = {sizeof *out, 0, {busy, std::strlen(busy)}, 0, 0};
            return KILN_OK;
        }
        g_h->volume_step = g_h->step;
        g_h->last_volume_excluded = excluded && excluded_count ? excluded[0] : 0;
        g_h->last_volume_half_extents = req->half_extents;
        g_h->last_volume_center = req->center;
        g_h->last_volume_exclusions.assign(excluded, excluded + excluded_count);
        ++g_h->volume_calls;
        out->ok = g_h->volume_reason ? 0 : 1;
        out->total = g_h->volume_clear ? 0u : 1u;
        out->written = g_h->volume_written;
        if (g_h->volume_reason) out->reason = {g_h->volume_reason, std::strlen(g_h->volume_reason)};
        if (req->center.y - req->half_extents.y < std::ceil(g_h->cell_surface / 0.5) * 0.5) {
            out->ok = 0;
            out->total = 0;
            out->written = 0;
            static constexpr char kUncertain[] = "VoxelVolumeUncertain";
            out->reason = {kUncertain, sizeof kUncertain - 1};
        }
        return KILN_OK;
    }
    static KilnResult KILN_CALL queries_playable_bounds(KilnQueryPlayableBounds* out) {
        ++g_h->game_reads;
        CHECK(out->size == sizeof *out);
        out->ok = g_h->bounds_known;
        out->min = {0, 0, 0};
        out->max = {1000, 500, 1000};
        return KILN_OK;
    }
    static KilnResult KILN_CALL queries_water(KilnOwner, const KilnQueryWaterRequest* req, KilnQueryWaterResult* out) {
        CHECK(req->size == sizeof *req && !req->reserved && out->size >= sizeof *out);
        ++g_h->water_calls;
        if (g_h->water_rc != KILN_OK) return g_h->water_rc;
        out->ok = g_h->water_ok;
        out->wet = g_h->water_ok && (g_h->wet_at ? g_h->wet_at(req->at.x, req->at.y, req->at.z) : g_h->water_wet);
        return KILN_OK;
    }

    static KilnResult KILN_CALL profiles_resolved_json(KilnStr name, char* buf, size_t cap, size_t* out_len) {
        if (!is_str(name, "kiln:movementProfiles")) return KILN_ERR_NOT_FOUND;
        *out_len = g_h->profiles_json.size();
        if (g_h->profiles_json.size() >= cap) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(buf, g_h->profiles_json.data(), g_h->profiles_json.size() + 1);
        return KILN_OK;
    }

    static uintptr_t KILN_CALL tap_address(uint32_t id, uint32_t index) {
        if (id != fly::kStableId) return 0;
        if (index == fly::tap_activeVelocityStore::kTapIndex) return g_h->sym_active;
        if (index == fly::tap_neutralVelocityStore::kTapIndex) return g_h->sym_neutral;
        return 0;
    }
    static uint32_t KILN_CALL tap_state(uint32_t id, uint32_t index) {
        return tap_address(id, index) ? KILN_GF_STATE_RESOLVED : KILN_GF_STATE_UNRESOLVED;
    }
    static KilnResult KILN_CALL subscribe_tap(KilnOwner owner, const KilnGameFuncTapDesc* desc,
                                               KilnGameTapFn fn, void* user, KilnHandle* out) {
        if (desc && desc->func_id != fly::kStableId) {
            *out = ++g_h->next_step_hook;
            g_h->step_hooks[*out] = {desc->func_id, desc->tap_index, nullptr, fn, user, desc->destroy_user};
            return KILN_OK;
        }
        if (owner != g_owner || !desc || !fn || !out || desc->mode != KILN_GF_TAP_MODIFY ||
            !(desc->flags & KILN_GF_SUB_CHECKED) || !tap_address(desc->func_id, desc->tap_index) ||
            desc->tap_index >= g_h->taps.size()) return KILN_ERR_INVALID_ARGUMENT;
        if (g_h->refuse_neutral && desc->tap_index == fly::tap_neutralVelocityStore::kTapIndex)
            return KILN_ERR_UNAVAILABLE;
        auto& tap = g_h->taps[desc->tap_index];
        CHECK(!tap.fn);
        tap = {fn, user, desc->destroy_user, desc->on_disabled};
        *out = 501 + desc->tap_index;
        return KILN_OK;
    }
    static KilnResult KILN_CALL unsubscribe(KilnHandle h) {
        if (const auto it = g_h->step_hooks.find(h); it != g_h->step_hooks.end()) {
            if (it->second.destroy) it->second.destroy(it->second.user);
            g_h->step_hooks.erase(it);
            return KILN_OK;
        }
        if (h < 501 || h > 502) return KILN_ERR_NOT_FOUND;
        auto& tap = g_h->taps[h - 501];
        if (tap.destroy) tap.destroy(tap.user);
        tap = {};
        return KILN_OK;
    }

    static KilnResult KILN_CALL caps_find(KilnStr name, KilnCapRow* out) {
        static const char kGateText[] = KILN_CAP_GATE_TEXT "test";
        out->state = is_str(name, g_h->unavailable_cap) ? KILN_CAP_UNAVAILABLE : KILN_CAP_AVAILABLE;
        out->reason = KILN_CAP_REASON_NONE;
        out->text = {nullptr, 0};
        if ((is_str(name, "creature_control.flight.landing") && g_h->caps_held_landing) ||
            (is_str(name, "creature_control.flight.profiles") && g_h->caps_held_profiles)) {
            out->state = KILN_CAP_UNAVAILABLE;
            out->reason = KILN_CAP_REASON_POLICY;
            out->text = {kGateText, sizeof kGateText - 1};
        }
        return KILN_OK;
    }

    static uint32_t KILN_CALL gf_state(uint32_t stable_id) {
        if (stable_id == kiln::gate::functions::world::currentEntityId::kStableId) return g_h->current_entity_state;
        return KILN_GF_STATE_UNRESOLVED;
    }
    static KilnResult KILN_CALL gf_call(KilnOwner, uint32_t stable_id, KilnCallFrame* frame) {
        if (stable_id != kiln::gate::functions::world::currentEntityId::kStableId) return KILN_ERR_NOT_FOUND;
        ++g_h->current_entity_calls;
        if (g_h->current_entity_call_rc != KILN_OK) return g_h->current_entity_call_rc;
        auto* out_entity = reinterpret_cast<uint32_t*>(static_cast<uintptr_t>(frame->gpr[1]));
        *out_entity = g_h->current_entity_result;
        frame->rax = g_h->current_entity_null ? 0 : frame->gpr[1];
        return KILN_OK;
    }

    // kiln.world's wraps: Kiln's stage after the engine's turning step, run by tick() the way the engine runs it
    struct SliceId {
        uint32_t id, pad[3];
    };
    struct Turning {
        bool present = true;           // this world has the program
        bool writes_transform = true;  // and it declares the write to CurrentTransform
        uint32_t state = KILN_WRAP_ACTIVE;
        KilnWrapStageFn fn = nullptr;
        void* user = nullptr;
        uint32_t wraps = 0, unwraps = 0, marks = 0;
        std::function<void(FakeEntity&)> engine;  // what the engine's own step does to a rotation first
        std::vector<SliceId> ids;
        std::map<KilnEntity, std::array<uint8_t, 64>> slots;
        std::vector<KilnEntity> marked;
    } turning;

    static int32_t KILN_CALL turning_find(uint32_t kind, KilnStr name) {
        return kind == KILN_WORLD_SERVER && g_h->turning.present && is_str(name, "actor_rotation") ? 5 : -1;
    }
    static int32_t KILN_CALL turning_list(uint32_t kind, int32_t index, int32_t list, KilnStr* names, uint32_t capacity) {
        CHECK(kind == KILN_WORLD_SERVER && index == 5);
        if (list != KILN_GAME_LIST_WRITE) return 0;
        static const KilnStr kNames[] = {{"Actor", 5}, {"CurrentTransform", 16}};
        const int32_t n = g_h->turning.writes_transform ? 2 : 1;
        for (int32_t i = 0; i < n && static_cast<uint32_t>(i) < capacity; ++i) names[i] = kNames[i];
        return n;
    }
    static KilnResult KILN_CALL turning_wrap(KilnOwner owner, uint32_t kind, int32_t index, int32_t stage, int32_t,
                                             KilnWrapStageFn fn, void* user, KilnHandle* out) {
        CHECK(owner == g_owner && kind == KILN_WORLD_SERVER && index == 5 && stage == KILN_WRAP_AFTER && fn);
        CHECK(!g_h->turning.fn);
        g_h->turning.fn = fn;
        g_h->turning.user = user;
        *out = 700 + ++g_h->turning.wraps;
        return KILN_OK;
    }
    static KilnResult KILN_CALL turning_unwrap(KilnHandle) {
        g_h->turning.fn = nullptr;
        ++g_h->turning.unwraps;
        return KILN_OK;
    }
    static KilnResult KILN_CALL turning_info(KilnHandle, KilnGameWrapInfo* out) {
        out->state = g_h->turning.state;
        out->disabled = 0;
        out->gone = 0;
        out->detail[0] = 0;
        return KILN_OK;
    }
    static KilnResult KILN_CALL turning_iterate(KilnGameSlice*, KilnSliceEntityFn each, void* user) {
        for (uint32_t row = 0; row < g_h->turning.ids.size(); ++row) {
            uint64_t iter[2]{g_h->turning.ids[row].id, 0};
            if (each(iter, row, g_h->turning.ids[row].id, user)) break;
        }
        return KILN_OK;
    }
    static void* KILN_CALL turning_slot(KilnGameSlice*, const uint64_t* iter, int32_t list, int32_t i, uint32_t* size,
                                        uint8_t* writable) {
        CHECK(list == KILN_GAME_LIST_WRITE && i == 1);
        if (size) *size = 64;
        if (writable) *writable = 1;
        return g_h->turning.slots.at(static_cast<KilnEntity>(iter[0])).data();
    }
    static KilnResult KILN_CALL turning_mark(KilnGameSlice*, const uint64_t* iter, int32_t list, int32_t i) {
        CHECK(list == KILN_GAME_LIST_WRITE && i == 1);
        g_h->turning.marked.push_back(static_cast<KilnEntity>(iter[0]));
        ++g_h->turning.marks;
        return KILN_OK;
    }
    // Only what was marked counts: an unmarked write wouldn't reach the clients.
    void turn() {
        auto& t = turning;
        t.ids.clear(), t.slots.clear(), t.marked.clear();
        for (auto& [id, ent] : entities) {
            if (!ent.exists || !ent.has_transform) continue;
            if (t.engine) t.engine(ent);
            ent.sync_buffers();
            t.slots[id] = ent.transform_bytes;
            t.ids.push_back({id, {}});
        }
        if (!t.fn || t.ids.empty()) return;
        KilnGameSlice slice{};
        slice.size = sizeof slice;
        slice.world_kind = KILN_WORLD_SERVER;
        slice.count = static_cast<uint32_t>(t.ids.size());
        slice.entity_ids = &t.ids[0].id;
        slice.entity_stride = sizeof(SliceId);
        slice.step = step;
        slice.stage = KILN_WRAP_AFTER;
        t.fn(&slice, t.user);
        for (const KilnEntity id : t.marked)
            std::memcpy(&entities.at(id).orientation, t.slots.at(id).data() + 24, sizeof(Quat));
    }

    Harness() {
        g_h = this;
        g_world_stopping_flag = false;
        g_ledger_ready = true;
        g_lab_session = false;
        g_ready_calls = g_lab_calls = 0;
        g_last_ridden_cap = KILN_CAP_REASON_SESSION;
        g_last_ridden_text.clear();
        refresh_gates();
        airborne_api.header = {sizeof airborne_api, KILN_WORLD_AIRBORNE_INTERNAL_VERSION};
        airborne_api.set = &air_set;
        airborne_api.riding = &air_riding;
        creatures_api.header = {sizeof creatures_api, KILN_CREATURES_INTERNAL_VERSION};
        creatures_api.own_run_speed = &own_run;
        lifetime_api.header = {sizeof lifetime_api, KILN_WORLD_LIFETIME_INTERNAL_VERSION};
        lifetime_api.current = &lifetime_current;
        g_layout = Layout{};

        api.size = sizeof api;
        api.service = &api_service;
        api.feature = &api_feature;
        api.constant = &api_constant;
        api.world = &api_world;

        world_api.header = {sizeof world_api, KILN_WORLD_VERSION};
        world_api.component_hash = &world_hash;
        world_api.component = &world_component;
        world_api.template_component = &world_template_component;
        world_api.position = &world_position;
        world_api.exists = [](KilnEntity e) {
            const auto it = g_h->entities.find(e);
            return it != g_h->entities.end() && it->second.exists;
        };
        world_api.register_program = &world_register_program;
        world_api.unregister_program = &unregister_program;
        world_api.capabilities = []() -> uint32_t { return g_h->world_caps; };
        world_api.program_slot = &world_program_slot;
        world_api.program_info = &world_program_info;
        world_api.write_other = &world_write_other;
        world_api.program_emit = &world_program_emit;
        world_api.game_program_find = &turning_find;
        world_api.game_program_list = &turning_list;
        world_api.game_program_wrap = &turning_wrap;
        world_api.game_program_unwrap = &turning_unwrap;
        world_api.game_wrap_info = &turning_info;
        world_api.game_slice_iterate = &turning_iterate;
        world_api.game_slice_slot = &turning_slot;
        world_api.game_slice_mark = &turning_mark;

        queries_api.header = {sizeof queries_api, KILN_QUERIES_VERSION};
        queries_api.ray_voxels_by = &queries_ray_voxels_by;
        queries_api.placement_volume_by = &queries_placement_volume_by;
        queries_api.water = &queries_water;
        queries_api.playable_bounds = &queries_playable_bounds;
        attachments_api.header = {sizeof attachments_api, KILN_ATTACHMENTS_VERSION};
        attachments_api.watch = &attachments_watch;
        attachments_api.unwatch = &attachments_unwatch;

        profiles_api.header = {sizeof profiles_api, KILN_REGISTRY_DECLARED_VERSION};
        profiles_api.resolved_json = &profiles_resolved_json;

        caps_api.header = {sizeof caps_api, KILN_CAPS_VERSION};
        caps_api.find = &caps_find;

        gf_api.header = {sizeof gf_api, KILN_GATE_FUNCTIONS_VERSION};
        gf_api.call = &gf_call;
        gf_api.state = &gf_state;
        gf_api.tap_address = &tap_address;
        gf_api.tap_state = &tap_state;
        gf_api.subscribe = &subscribe;
        gf_api.subscribe_tap = &subscribe_tap;
        gf_api.unsubscribe = &unsubscribe;

        g_api = &api;
        g_broker = &broker;
        kiln::gate::functions::bind(&gf_api);
        flight_reset_for_test();

        broker.set_lifetime(&lifetime_same);
        broker.set_world(epoch, "test");
        broker.set_operational(true, "");
    }

    ~Harness() {
        flight_reset_for_test();
        CHECK(!taps[0].fn && !taps[1].fn && step_hooks.empty());
        kiln::gate::functions::bind(nullptr);
        g_broker = nullptr;
        g_api = nullptr;
        g_h = nullptr;
    }

    bool register_flight(bool landing_ok = true, bool profile_ok = true, bool entry_ok = true, bool run_ok = true,
                         bool attitude_ok = true, bool body_ok = true, bool contact_ok = true,
                         bool water_ok = true) {
        std::string why;
        return flight_register(&world_api, landing_ok, profile_ok, entry_ok, run_ok, attitude_ok, body_ok, contact_ok, water_ok, &why);
    }

    FakeEntity& add_entity(KilnEntity e, uint32_t inc = 1) {
        auto& ent = entities[e];
        ent.incarnation = inc;
        ent.steering_bytes.assign(80, 0x22);
        return ent;
    }

    KilnControlState grant_lease(KilnEntity e, uint32_t role = KILN_CONTROL_ROLE_PET_FOLLOW, KilnOwner owner = kOwner) {
        KilnControlBodyKey key{};
        CHECK(broker.bind(owner, e, KILN_CONTROL_BASELINE_ENEMY, 1, &key) == KILN_OK);
        uint64_t req_id = 0;
        CHECK(broker.next_request(owner, &req_id) == KILN_OK);
        KilnControlRequest req{};
        req.size = sizeof req;
        req.role = role;
        req.body = key;
        req.request_id = req_id;
        KilnControlState st{};
        st.size = sizeof st;
        CHECK(broker.acquire(owner, &req, &st) == KILN_OK);
        CHECK(st.lease != 0);
        tick(2);
        st.size = sizeof st;
        CHECK(broker.query(st.lease, &st) == KILN_OK);
        CHECK(st.lease_state == KILN_CONTROL_ACTIVE);
        return st;
    }

    KilnFlightAuthority authority_of(const KilnControlState& st) const {
        return KilnFlightAuthority{st.body, st.lease, st.transition_sequence};
    }

    void run_broker_ops(const std::vector<Op>& ops) {
        for (const Op& op : ops) {
            auto it = entities.find(op.entity);
            if (it == entities.end() || !it->second.exists) continue;
            auto& ent = it->second;
            if (op.incarnation && op.incarnation != ent.incarnation) continue;
            switch (op.kind) {
                case OpKind::ZeroInput:
                    zero_input(ent.input_bytes.data(), static_cast<uint32_t>(ent.input_bytes.size()), InputLayout{});
                    break;
                case OpKind::RemoveSteering:
                    ent.steering = false;
                    break;
                case OpKind::AddSteering:
                    ent.steering = true;
                    ent.steering_bytes = op.data;
                    break;
                case OpKind::RemoveBehavior:
                    ent.enemy_ai = false;
                    break;
            }
        }
    }

    void tick(int count = 1, uint32_t clock_delta = 1, bool run_program = true) {
        for (int i = 0; i < count; ++i) {
            ++step;
            sim_ns += static_cast<uint64_t>(std::min<uint32_t>(clock_delta, 60u)) * kSecond / 60;
            std::vector<Op> ops;
            broker.pre(sim_ns, &ops);
            run_broker_ops(ops);
            KilnTickInfo info{};
            info.size = sizeof info;
            info.world_kind = KILN_WORLD_SERVER;
            info.step = step;
            info.clock_delta = clock_delta;
            refresh_gates();
            if (ground_each) ground_program_update(epoch, broker_program_id, step);
            flight_pre(epoch, broker_program_id, &info, sim_ns);
            if (run_program && ground_each) {
                uint64_t iter[4]{0, 0, 0, 0};
                ground_each(reinterpret_cast<KilnProgramCtx*>(0x1000), iter, 0, ground_user);
            }
            if (run_program && program_each) {
                uint64_t iter[2]{1, 0};
                program_each(reinterpret_cast<KilnProgramCtx*>(0x1000), iter, 0, program_user);
            }
            if (run_program) turn();
        }
    }

    // Invokes the installed active or neutral flight tap with a valid job/context layout pointing to server_storage
    // (or wrong_storage=true to test filtering). Returns the resulting xmm6 x/y and rbx z + upper 32 bits.
    struct StoreOutcome {
        FlightVector velocity;
        uint32_t rbx_upper;
    };
    StoreOutcome invoke_store(bool active, KilnEntity e, FlightVector initial = {99, 99, 99},
                              uint32_t rbx_upper_in = 0xDEADBEEFu, bool wrong_storage = false) {
        uintptr_t storage_ptr =
            wrong_storage ? reinterpret_cast<uintptr_t>(world_mem) : reinterpret_cast<uintptr_t>(world_mem) + kStorageOffset;
        uintptr_t job = reinterpret_cast<uintptr_t>(&storage_ptr);
        uintptr_t ctx = reinterpret_cast<uintptr_t>(&job);
        current_entity_result = e;
        KilnRegisters regs{};
        regs.rsi = reinterpret_cast<uintptr_t>(&ctx);
        regs.rax = 1;
        std::memcpy(regs.xmm6.bytes, &initial.x, 4);
        std::memcpy(regs.xmm6.bytes + 4, &initial.y, 4);
        regs.rbx = (uint64_t{rbx_upper_in} << 32) | std::bit_cast<uint32_t>(initial.z);
        const auto& tap = taps[active ? fly::tap_activeVelocityStore::kTapIndex : fly::tap_neutralVelocityStore::kTapIndex];
        CHECK(tap.fn != nullptr);
        const uint64_t tail = 0xfedcba9876543210ULL;
        std::memcpy(regs.xmm6.bytes + 8, &tail, sizeof tail);
        if (tap.fn) tap.fn(&regs, 0, tap.user);
        CHECK(std::memcmp(regs.xmm6.bytes + 8, &tail, sizeof tail) == 0);
        StoreOutcome out{};
        std::memcpy(&out.velocity.x, regs.xmm6.bytes, 4);
        std::memcpy(&out.velocity.y, regs.xmm6.bytes + 4, 4);
        out.velocity.z = std::bit_cast<float>(static_cast<uint32_t>(regs.rbx & 0xffffffffu));
        out.rbx_upper = static_cast<uint32_t>(regs.rbx >> 32);
        return out;
    }

    KilnFlightProfile hover_profile(float h = 6, float c = 4, float a = 20, float ceil = 14) const {
        return KilnFlightProfile{sizeof(KilnFlightProfile), KILN_FLIGHT_HOVER, h, c, a, ceil, 0, 0};
    }
    KilnFlightProfile momentum_profile(float h = 6, float c = 4, float a = 20, float ceil = 14,
                                       float decel = 2, float turn = 90) const {
        return KilnFlightProfile{sizeof(KilnFlightProfile), KILN_FLIGHT_MOMENTUM, h, c, a, ceil, decel, turn};
    }
    KilnFlightState inspect(const KilnFlightAuthority& a, KilnOwner owner = kOwner) {
        KilnFlightState s{};
        s.size = sizeof s;
        CHECK(flight_inspect(owner, &a, &s) == KILN_OK);
        return s;
    }
    uint32_t drive(const KilnFlightAuthority& a, FlightVector move, FlightVector look = {1, 0, 0}, KilnOwner owner = kOwner) {
        KilnFlightCommand cmd{sizeof cmd, 0, a, move.x, move.y, move.z, look.x, look.y, look.z};
        uint32_t res = 99;
        CHECK(flight_submit(owner, &cmd, &res) == KILN_OK);
        return res;
    }
    uint32_t fly(const KilnFlightAuthority& a, FlightVector v, FlightVector look = {1, 0, 0}, KilnOwner owner = kOwner) {
        KilnFlightVelocity q{};
        q.size = sizeof q;
        q.authority = a;
        q.velocity_x = v.x, q.velocity_y = v.y, q.velocity_z = v.z;
        q.look_x = look.x, q.look_y = look.y, q.look_z = look.z;
        uint32_t res = 99;
        CHECK(flight_submit_velocity(owner, &q, &res) == KILN_OK);
        return res;
    }
    // A velocity order that carries an attitude; the answer's KilnResult, and the flight result in *res.
    KilnResult tilt_order(const KilnFlightAuthority& a, const Quat& q, uint32_t* res, FlightVector v = {5, 0, 0},
                          uint32_t flags = 1) {
        KilnFlightVelocity o{};
        o.size = sizeof o;
        o.flags = flags;
        o.authority = a;
        o.velocity_x = v.x, o.velocity_y = v.y, o.velocity_z = v.z;
        o.attitude[0] = q.x, o.attitude[1] = q.y, o.attitude[2] = q.z, o.attitude[3] = q.w;
        return flight_submit_velocity(kOwner, &o, res);
    }
    // The same, turning about a point of the body.
    KilnResult pivot_order(const KilnFlightAuthority& a, const Quat& q, const FlightVector& point, uint32_t* res,
                           FlightVector v = {5, 0, 0}, uint32_t size = sizeof(KilnFlightVelocity), uint32_t flags = 3) {
        KilnFlightVelocity o{};
        o.size = size;
        o.flags = flags;
        o.authority = a;
        o.velocity_x = v.x, o.velocity_y = v.y, o.velocity_z = v.z;
        o.attitude[0] = q.x, o.attitude[1] = q.y, o.attitude[2] = q.z, o.attitude[3] = q.w;
        o.pivot[0] = point.x, o.pivot[1] = point.y, o.pivot[2] = point.z;
        return flight_submit_velocity(kOwner, &o, res);
    }
    // An order that names a place, at `max` m/s at most (0: none); with an attitude, and then a pivot, when they are given.
    KilnResult place_order(const KilnFlightAuthority& a, const KilnVec3& place, float max, uint32_t* res,
                           const Quat* q = nullptr, const FlightVector* point = nullptr,
                           uint32_t size = sizeof(KilnFlightVelocity), FlightVector v = {}) {
        KilnFlightVelocity o{};
        o.size = size;
        o.flags = KILN_FLIGHT_VELOCITY_PLACE;
        if (q) o.flags |= KILN_FLIGHT_VELOCITY_ATTITUDE;
        if (point) o.flags |= KILN_FLIGHT_VELOCITY_PIVOT;
        o.authority = a;
        o.velocity_x = v.x, o.velocity_y = v.y, o.velocity_z = v.z;
        if (q) o.attitude[0] = q->x, o.attitude[1] = q->y, o.attitude[2] = q->z, o.attitude[3] = q->w;
        if (point) o.pivot[0] = point->x, o.pivot[1] = point->y, o.pivot[2] = point->z;
        o.place = place;
        o.max_mps = max;
        return flight_submit_velocity(kOwner, &o, res);
    }
    uint32_t fly_to(const KilnFlightAuthority& a, const KilnVec3& place, float max = 0) {
        uint32_t res = 99;
        CHECK(place_order(a, place, max, &res) == KILN_OK);
        return res;
    }
    // A velocity order that stays on the ground.
    uint32_t walk(const KilnFlightAuthority& a, FlightVector v, uint32_t more = 0) {
        KilnFlightVelocity q{};
        q.size = sizeof q;
        q.flags = KILN_FLIGHT_VELOCITY_ON_GROUND | more;
        q.authority = a;
        q.velocity_x = v.x, q.velocity_y = v.y, q.velocity_z = v.z;
        q.attitude[3] = 1;
        uint32_t res = 99;
        CHECK(flight_submit_velocity(kOwner, &q, &res) == KILN_OK);
        return res;
    }
    uint32_t tilt(const KilnFlightAuthority& a, const Quat& q, FlightVector v = {5, 0, 0}) {
        uint32_t res = 99;
        CHECK(tilt_order(a, q, &res, v) == KILN_OK);
        return res;
    }
    // check_landing (start false) or land; style < 0: no KilnFlightLanding (right below, settle).
    KilnLandingCheck landing_call(const KilnFlightAuthority& a, bool start, int style, const KilnVec3* site, KilnOwner owner = kOwner) {
        KilnFlightLanding l{};
        l.size = sizeof l;
        l.style = style < 0 ? 0 : static_cast<uint32_t>(style);
        if (site) l.flags = 1, l.site = *site;
        KilnLandingCheck c{};
        c.size = sizeof c;
        CHECK((start ? flight_land_checked : flight_check_landing)(owner, &a, style < 0 && !site ? nullptr : &l, &c) == KILN_OK);
        return c;
    }
    KilnLandingCheck check(const KilnFlightAuthority& a, int style = -1, const KilnVec3* site = nullptr) {
        return landing_call(a, false, style, site);
    }
    KilnLandingCheck land(const KilnFlightAuthority& a, int style = -1, const KilnVec3* site = nullptr) {
        return landing_call(a, true, style, site);
    }
    KilnFlightState cancel(const KilnFlightAuthority& a) {
        KilnFlightState s{};
        s.size = sizeof s;
        CHECK(flight_cancel_landing(kOwner, &a, &s) == KILN_OK);
        return s;
    }
    size_t stops() const {
        size_t n = 0;
        for (const auto& e : emitted) n += e.name == "StopFlyingEvent";
        return n;
    }
    KilnFlightReading read(const KilnFlightAuthority& a, KilnOwner owner = kOwner) {
        KilnFlightReading r{};
        r.size = sizeof r;
        CHECK(flight_read(owner, &a, &r) == KILN_OK);
        return r;
    }
    // Whether the reading says where the body will be.
    bool available_reading(const KilnFlightAuthority& a) { return read(a).flags & KILN_FLIGHT_READING_AHEAD; }
    // As Kiln's own followers read it: the phase event any mod may listen to, the gaits.
    KilnFlightReading look(const KilnFlightAuthority& a) {
        KilnFlightReading r{};
        r.size = sizeof r;
        r.flags = KILN_FLIGHT_READING_LOOK_ONLY;
        CHECK(flight_read(kOwner, &a, &r) == KILN_OK && r.flags != KILN_FLIGHT_READING_LOOK_ONLY);
        return r;
    }
    // Without a profile: the body's and the declared defaults of `mode`.
    KilnFlightState take_off(const KilnFlightAuthority& a, uint32_t style, const KilnFlightProfile* p = nullptr,
                             uint32_t mode = KILN_FLIGHT_HOVER, const KilnFlightBody* body = nullptr) {
        KilnFlightTakeOff t{};
        t.size = sizeof t;
        t.style = style;
        t.profile.size = sizeof t.profile;
        t.profile.mode = mode;
        if (p) t.flags = 1, t.profile = *p;
        if (body) t.flags |= KILN_TAKE_OFF_BODY, t.body = *body;
        KilnFlightState s{};
        s.size = sizeof s;
        CHECK(flight_take_off(kOwner, &a, &t, &s) == KILN_OK);
        return s;
    }
};

BodyRead HarnessGame::read(KilnEntity e) {
    BodyRead r;
    auto it = g_h->entities.find(e);
    if (it == g_h->entities.end() || !it->second.exists) return r;
    const auto& b = it->second;
    r.exists = true;
    r.actor = true;
    r.input = true;
    r.steering = b.steering;
    r.enemy_ai = b.enemy_ai;
    r.readable = true;
    r.ready = (b.actor_flags & kReadyBit) != 0;
    r.dead = (b.actor_flags & kDeadBit) != 0;
    r.action_active = b.action_active;
    r.observe_lifetime(g_ledger_ready ? KILN_OK : KILN_ERR_UNAVAILABLE, b.incarnation);
    return r;
}
bool HarnessGame::steering_bytes(KilnEntity e, std::vector<uint8_t>* out) {
    auto it = g_h->entities.find(e);
    if (it == g_h->entities.end() || !it->second.exists || !it->second.steering) return false;
    *out = it->second.steering_bytes;
    return true;
}
KilnResult HarnessGame::ai_layer(KilnEntity e, bool off) {
    auto it = g_h->entities.find(e);
    if (it == g_h->entities.end() || !it->second.exists) return KILN_ERR_NOT_FOUND;
    it->second.ai_off = off ? 1 : 0;
    return KILN_OK;
}
int HarnessGame::ai_enabled(KilnEntity e) {
    auto it = g_h->entities.find(e);
    if (it == g_h->entities.end() || !it->second.exists || !it->second.enemy_ai) return -1;
    return it->second.ai_off ? 0 : 1;
}
bool HarnessGame::destroy(KilnEntity e) {
    auto it = g_h->entities.find(e);
    if (it == g_h->entities.end()) return false;
    it->second.exists = false;
    return true;
}

// 1. Registration & gameFunctions (world.currentEntityId) checks
void test_registration_and_gamefunctions_current_entity_id() {
    // A controller can fly without a landing query. Never promise a seat a
    // controlled touchdown if no position can be certified on this build.
    for (const auto* missing : {"qualified/queries.collider_residency", "qualified/queries.collider_volume"}) {
        Harness h;
        h.missing_landing_feature = missing;
        CHECK(h.register_flight());
        h.tick();
        CHECK(g_last_flight_cap == KILN_CAP_REASON_NONE);
        CHECK(g_last_landing_cap == KILN_CAP_REASON_POLICY);
        CHECK(h.events_out_count == 2);
    }
    {
        Harness h;
        h.sym_active = 0;
        CHECK(!h.register_flight());
        h.sym_active = kActiveTarget;
        h.refuse_neutral = true;
        CHECK(!h.register_flight());
        CHECK(!h.taps[0].fn && !h.taps[1].fn);
    }
    {
        Harness h;
        CHECK(h.register_flight());
        CHECK(h.taps[0].fn && h.taps[1].fn);
        CHECK(h.taps[0].disabled && h.taps[1].disabled);
        h.tick();
        if (h.taps[1].disabled) h.taps[1].disabled(502, h.taps[1].user);
        h.tick();
        CHECK(g_last_flight_cap == KILN_CAP_REASON_FAULTED);
    }
    {
        Harness h;
        h.current_entity_state = KILN_GF_STATE_UNRESOLVED;
        CHECK(!h.register_flight());
        h.current_entity_state = KILN_GF_STATE_RESOLVED;
        h.sym_neutral = h.sym_active;
        CHECK(!h.register_flight());
        h.sym_neutral = kNeutralTarget;
        h.profiles_json = R"({"staged":true,"entries":{"kiln:hover":{"accelerationMultiplier":1.0}}})";
        CHECK(h.register_flight());
        // Missing kiln:momentum must disable profiles_available even if kiln:hover is present.
        CHECK(g_last_profiles_cap == KILN_CAP_REASON_SYMBOL_MISSING);
    }
    {
        Harness h;
        CHECK(h.register_flight());
        CHECK(g_last_profiles_cap == KILN_CAP_REASON_SESSION);
        CHECK(g_last_landing_cap == KILN_CAP_REASON_SESSION);
        CHECK(h.events_out_count == 3);

        h.add_entity(2000, 1);
        const auto lease = h.grant_lease(2000);
        const auto auth = h.authority_of(lease);
        const auto prof = h.hover_profile();
        KilnFlightState st{}; st.size = sizeof st;
        CHECK(flight_start(kOwner, &auth, &prof, &st) == KILN_OK);
        CHECK(st.result == KILN_FLIGHT_ACCEPTED && st.phase == KILN_FLIGHT_AIRBORNE);
        h.tick();

        // Wrong world storage must not call world.currentEntityId and must leave registers untouched.
        const uint32_t calls_before = h.current_entity_calls;
        const auto wrong = h.invoke_store(false, 2000, {7, 8, 9}, 0xCAFEBABEu, /*wrong_storage=*/true);
        CHECK(h.current_entity_calls == calls_before);
        CHECK(wrong.velocity.x == 7 && wrong.velocity.y == 8 && wrong.velocity.z == 9 && wrong.rbx_upper == 0xCAFEBABEu);

        // Faulting world.currentEntityId must leave registers untouched.
        h.current_entity_call_rc = KILN_GF_ERR_FAULTED;
        const auto faulted = h.invoke_store(false, 2000, {4, 5, 6}, 0x12345678u);
        CHECK(h.current_entity_calls == calls_before + 1);
        CHECK(faulted.velocity.x == 4 && faulted.velocity.y == 5 && faulted.velocity.z == 6 && faulted.rbx_upper == 0x12345678u);

        // A null game result invalidates even a populated out parameter.
        h.current_entity_call_rc = KILN_OK;
        h.current_entity_null = true;
        const auto missing = h.invoke_store(false, 2000, {4, 5, 6}, 0x12345678u);
        CHECK(h.current_entity_calls == calls_before + 2);
        CHECK(missing.velocity.x == 4 && missing.velocity.y == 5 && missing.velocity.z == 6 && missing.rbx_upper == 0x12345678u);

        // Resolved world.currentEntityId writes velocity and preserves upper 32 bits of RBX.
        h.current_entity_null = false;
        const auto neutral = h.invoke_store(false, 2000, {4, 5, 6}, 0xABCD1234u);
        CHECK(h.current_entity_calls == calls_before + 3);
        CHECK(neutral.velocity.x == 0 && neutral.velocity.y == 0 && neutral.velocity.z == 0 && neutral.rbx_upper == 0xABCD1234u);

        // Active store still refused before neutral witness is recorded by next Pre.
        const auto active_early = h.invoke_store(true, 2000, {4, 5, 6}, 0x11223344u);
        CHECK(active_early.velocity.x == 4 && active_early.velocity.y == 5 && active_early.velocity.z == 6);
    }
}

// 2. Grounded takeoff: MovementCollider readiness gate, State 0 -> State 1 bounded retry, non-steerable TakingOff, timeout
void test_grounded_takeoff_collider_gate_and_retry() {
    {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(2009);
        body.actor_flags = kReadyBit | kGroundedBit;
        body.has_collider = false;
        const auto auth = h.authority_of(h.grant_lease(2009));
        const auto profile = h.hover_profile();
        KilnFlightState state{}; state.size = sizeof state;
        CHECK(flight_start(kOwner, &auth, &profile, &state) == KILN_OK && state.result == KILN_FLIGHT_UNSUPPORTED_BODY);
        CHECK(!flight_owns_body(2009));
        body.has_collider = true;
        body.input_size = g_layout.input_size - 1;
        CHECK(flight_start(kOwner, &auth, &profile, &state) == KILN_OK && state.result == KILN_FLIGHT_UNSUPPORTED_BODY);
        CHECK(!flight_owns_body(2009));
        body.input_size = 0;
        CHECK(flight_start(kOwner, &auth, &profile, &state) == KILN_OK && state.result == KILN_FLIGHT_UNSUPPORTED_BODY);
        CHECK(!flight_owns_body(2009));
    }
    {
        Harness h;
        CHECK(h.register_flight());
        auto& dragon = h.add_entity(2010, 3);
        dragon.actor_flags = kReadyBit | kGroundedBit;
        dragon.position = {0, 0.05, 0};
        dragon.collider_enabled = true;
        dragon.collider_result_set = false;  // collider has not produced a ground sample yet (DynamicFlying State 0)

        const auto lease = h.grant_lease(2010);
        const auto auth = h.authority_of(lease);
        const auto prof = h.hover_profile(6, 4, 20, 25);
        KilnFlightState st{}; st.size = sizeof st;
        CHECK(flight_start(kOwner, &auth, &prof, &st) == KILN_OK);
        CHECK(st.result == KILN_FLIGHT_ACCEPTED && st.phase == KILN_FLIGHT_TAKING_OFF);
        CHECK(flight_owns_body(2010));

        // DriveFlight refused during TakingOff, ActorInput stays zero, zero StartFlyingEvent while collider.m_isSet == 0.
        CHECK(h.drive(auth, {1, 0, 0}) == KILN_FLIGHT_NOT_READY);
        h.tick(3);
        CHECK(h.emitted.empty());
        CHECK(dragon.read_input_world_move().x == 0);

        // Collider becomes ready: StartFlyingEvent is emitted once, not spammed on the next tick.
        dragon.collider_result_set = true;
        h.tick(1);
        CHECK(h.emitted.size() == 1 && h.emitted[0].name == "StartFlyingEvent" && h.emitted[0].target == 2010);
        h.tick(5);  // < 250 ms: must NOT spam
        CHECK(h.emitted.size() == 1);

        // Advance >= 250 ms while still grounded & !action (engine State 0 ignored first event): retries cleanly.
        h.tick(15);
        CHECK(h.emitted.size() == 2 && h.emitted[1].name == "StartFlyingEvent");

        // Engine enters State 5 (TakingOff root motion): action_active = true, then kFlyingBit set while action still active.
        dragon.action_active = true;
        h.tick(20);
        CHECK(h.emitted.size() == 2);  // never emits while action_active
        CHECK(h.inspect(auth).phase == KILN_FLIGHT_TAKING_OFF);
        dragon.actor_flags = kReadyBit | kFlyingBit;
        dragon.position.y = 4.0;
        h.tick(10);
        CHECK(h.inspect(auth).phase == KILN_FLIGHT_TAKING_OFF);
        CHECK(h.drive(auth, {1, 0, 0}) == KILN_FLIGHT_NOT_READY);

        // Takeoff clip finishes: Airborne, neutral store arms on first tick, then DriveFlight accepted.
        dragon.action_active = false;
        h.tick(1);
        CHECK(h.inspect(auth).phase == KILN_FLIGHT_AIRBORNE);
        CHECK(h.inspect(auth).result == KILN_FLIGHT_NOT_READY);  // waiting for neutral store witness
        h.invoke_store(false, 2010);
        h.tick(1);
        const auto armed = h.inspect(auth);
        CHECK(armed.phase == KILN_FLIGHT_AIRBORNE && armed.result == KILN_FLIGHT_ACCEPTED);
        CHECK(std::abs(armed.clearance_metres - 4.0f) < 0.01f);
        CHECK(h.drive(auth, {0, 1, 0}) == KILN_FLIGHT_ACCEPTED);
    }
    {
        // Grounded takeoff 10 s timeout when collider never becomes ready.
        Harness h;
        CHECK(h.register_flight());
        auto& stuck = h.add_entity(2011, 4);
        stuck.actor_flags = kReadyBit | kGroundedBit;
        stuck.collider_enabled = false;
        const auto lease = h.grant_lease(2011);
        const auto auth = h.authority_of(lease);
        const auto prof = h.hover_profile();
        KilnFlightState st{}; st.size = sizeof st;
        CHECK(flight_start(kOwner, &auth, &prof, &st) == KILN_OK);
        h.tick(55, 12);  // 55 * 12/60 = 11 s
        const auto timed = h.inspect(auth);
        CHECK(timed.phase == KILN_FLIGHT_TIMED_OUT && timed.result == KILN_FLIGHT_NOT_READY);
        CHECK(!flight_owns_body(2011));
        CHECK(h.emitted.empty());
    }
}

// 3. Hover, momentum, ceiling/unknown-floor, declared profiles, and unsupported bodies
void test_hover_momentum_and_profiles() {
    Harness h;
    CHECK(h.register_flight());

    // Unsupported ground body (no Flying template) -> UnsupportedBody
    auto& ground_only = h.add_entity(2020, 1);
    ground_only.has_flying = false;
    ground_only.actor_flags = kReadyBit | kGroundedBit;
    const auto g_lease = h.grant_lease(2020);
    const auto g_auth = h.authority_of(g_lease);
    const auto prof = h.hover_profile();
    KilnFlightState st{}; st.size = sizeof st;
    CHECK(flight_start(kOwner, &g_auth, &prof, &st) == KILN_OK);
    CHECK(st.result == KILN_FLIGHT_UNSUPPORTED_BODY);

    // Default hover profile (kiln:movementProfiles): unstaged refused, staged sampled once per transition.
    auto& flyer = h.add_entity(2021, 2);
    flyer.position = {0, 35.0, 0};  // 35 m above floor (tests max(ceiling + 30, 40) even with low ceiling)
    flyer.run_speed = 10.0f;
    flyer.max_acceleration = 8.0f;
    const auto f_lease = h.grant_lease(2021);
    const auto f_auth = h.authority_of(f_lease);

    h.profiles_json = R"({"staged":false,"entries":{"kiln:hover":{"accelerationMultiplier":1.0},"kiln:momentum":{"accelerationMultiplier":1.5,"deceleration":2.0,"turnRate":90.0}}})";
    CHECK(flight_start(kOwner, &f_auth, nullptr, &st) == KILN_OK && st.result == KILN_FLIGHT_UNAVAILABLE);

    h.profiles_json = R"({"staged":true,"entries":{"kiln:hover":{"accelerationMultiplier":2.0},"kiln:momentum":{"accelerationMultiplier":1.5,"deceleration":2.0,"turnRate":90.0}}})";
    CHECK(flight_start(kOwner, &f_auth, nullptr, &st) == KILN_OK && st.result == KILN_FLIGHT_ACCEPTED);
    // First airborne tick arms neutral store; second tick runs active store and accepts commands.
    h.tick(1);
    h.invoke_store(false, 2021);
    h.tick(1);
    h.invoke_store(true, 2021);
    CHECK(h.drive(f_auth, {1, 0, 0}) == KILN_FLIGHT_ACCEPTED);
    h.tick(1, 6);  // dt = 0.1 s -> delta_v = 16 * 0.1 = 1.6 m/s
    const auto active_v = h.invoke_store(true, 2021);
    CHECK(std::abs(active_v.velocity.x - 1.6f) < 0.01f);

    // Opposite mode (momentum) on the same live hover transition -> NotReady, hover stays active!
    const auto m_prof = h.momentum_profile();
    CHECK(flight_start(kOwner, &f_auth, &m_prof, &st) == KILN_OK && st.result == KILN_FLIGHT_NOT_READY &&
          st.phase == KILN_FLIGHT_AIRBORNE);

    // Unknown floor halts hover velocity and zeroes ActorInput move.
    flyer.velocity = {4, 2, 0};
    h.voxel_hit = false;
    CHECK(h.drive(f_auth, {1, 1, 0}) == KILN_FLIGHT_ACCEPTED);
    h.tick(1, 6);
    const auto halted = h.invoke_store(true, 2021);
    CHECK(halted.velocity.x == 0 && halted.velocity.y == 0 && halted.velocity.z == 0);
    CHECK(flyer.read_input_world_move().x == 0 && flyer.read_input_world_move().y == 0);
    h.voxel_hit = true;

    // Missing one velocity-store tick disarms FlightStoreWitness until NeutralStore is observed again.
    h.tick(1);  // no store invoked on this step
    h.tick(1);  // Pre sees stores_observed == 0 -> disarmed
    CHECK(h.drive(f_auth, {1, 0, 0}) == KILN_FLIGHT_NOT_READY);
    const auto disarmed = h.invoke_store(true, 2021, {7, 7, 7});
    CHECK(disarmed.velocity.x == 7 && disarmed.velocity.y == 7 && disarmed.velocity.z == 7);
    h.invoke_store(false, 2021);  // neutral re-arms
    h.tick(1);
    h.invoke_store(true, 2021);
    CHECK(h.drive(f_auth, {1, 0, 0}) == KILN_FLIGHT_ACCEPTED);

    // Low ceiling (2 m) still finds floor 35 m below (down >= 40 m) and caps upward climb to 0.
    auto& low_ceil = h.add_entity(2022, 3);
    low_ceil.position = {0, 35.0, 0};
    const auto lc_lease = h.grant_lease(2022);
    const auto lc_auth = h.authority_of(lc_lease);
    const auto lc_prof = h.hover_profile(6, 4, 20, 2.0f);
    CHECK(flight_start(kOwner, &lc_auth, &lc_prof, &st) == KILN_OK && st.result == KILN_FLIGHT_ACCEPTED);
    h.tick(1);
    h.invoke_store(false, 2022);
    h.tick(1);
    h.invoke_store(true, 2022);
    CHECK(std::abs(h.inspect(lc_auth).clearance_metres - 35.0f) < 0.01f);
    CHECK(h.drive(lc_auth, {0, 1, 0}) == KILN_FLIGHT_ACCEPTED);
    h.tick(1, 6);
    CHECK(h.invoke_store(true, 2022).velocity.y <= 0.001f);

    // Momentum mode: incoming velocity coasting through neutral-store witness + bounded turn rate.
    auto& mom = h.add_entity(2023, 4);
    mom.position = {0, 10.0, 0};
    mom.velocity = {6, 0, 0};
    const auto m_lease = h.grant_lease(2023);
    const auto m_auth = h.authority_of(m_lease);
    const KilnFlightProfile m_def{sizeof m_def, KILN_FLIGHT_MOMENTUM_DEFAULTS, 0, 0, 0, 0, 0, 0};
    CHECK(flight_start(kOwner, &m_auth, &m_def, &st) == KILN_OK && st.result == KILN_FLIGHT_ACCEPTED);
    h.tick(1, 6);  // dt = 0.1 s, decel = 2 -> 6 - 0.2 = 5.8 m/s even during neutral witness handoff!
    const auto coast = h.invoke_store(false, 2023);
    CHECK(std::abs(coast.velocity.x - 5.8f) < 0.02f);
    h.tick(1, 6);
    h.invoke_store(true, 2023);
    // Request a 90-degree turn (+Z) over dt = 0.1 s: turn rate 90 deg/s limits turn to <= 9 deg.
    mom.velocity = {6, 0, 0};
    CHECK(h.drive(m_auth, {0, 0, 1}) == KILN_FLIGHT_ACCEPTED);
    h.tick(1, 6);
    const auto turned = h.invoke_store(true, 2023);
    const float angle_deg = std::atan2(turned.velocity.z, turned.velocity.x) * 180.0f / 3.14159265f;
    CHECK(angle_deg > 7.0f && angle_deg <= 9.5f);
}

// Without a ceiling the modes don't ask for the ground: nothing is known below, high over it or in a step without a ray.
void test_open_ceiling_needs_no_ground() {
    for (const bool momentum : {false, true}) {
        for (const float ceiling : {14.0f, INFINITY}) {
            const bool open = std::isinf(ceiling);
            Harness h;
            CHECK(h.register_flight());
            auto& flyer = h.add_entity(2030, 1);
            flyer.position = {0, 900.0, 0};
            const auto a = h.authority_of(h.grant_lease(2030));
            const auto p = momentum ? h.momentum_profile(6, 4, 20, ceiling, 2, 90) : h.hover_profile(6, 4, 20, ceiling);
            KilnFlightState s{}; s.size = sizeof s;
            CHECK(flight_start(kOwner, &a, &p, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
            h.tick(1);
            h.invoke_store(false, 2030);
            h.tick(1);
            h.invoke_store(true, 2030);
            h.voxel_hit = false;
            flyer.velocity = {4, 2, 0};
            CHECK(h.drive(a, {1, 1, 0}) == KILN_FLIGHT_ACCEPTED);
            h.tick(1, 6);
            const auto flown = h.invoke_store(true, 2030).velocity;
            CHECK(h.inspect(a).clearance_metres == -1);
            CHECK(open ? flown.x > 4 && flown.x <= 6 && flown.y > 2 && flown.y <= 4 : flown.x == 0 && flown.y == 0);
            CHECK((flyer.read_input_world_move().x != 0) == open);
        }
    }
}

// 4. Controlled landing: scaled envelopes, touchdown velocity release, 2.5 s authored clip, post-landing ground jump + re-takeoff, aborts
void test_controlled_landing_and_post_landing_handoff() {
    Harness h;
    CHECK(h.register_flight());

    // Paperwing-like scaled body (width=0.8, height=1.6, scale=(0.55, 1.75, 0.55) -> half width 0.22, height=2.8, release=0.98)
    auto& pw = h.add_entity(2030, 1);
    pw.position = {10.0, 6.0, 20.0};
    pw.collider_width = 0.8f;
    pw.collider_height = 1.6f;
    pw.scale = {0.55f, 1.75f, 0.55f};
    const auto lease = h.grant_lease(2030);
    const auto auth = h.authority_of(lease);
    const auto prof = h.hover_profile(6, 4, 20, 24);
    KilnFlightState st{}; st.size = sizeof st;
    CHECK(flight_start(kOwner, &auth, &prof, &st) == KILN_OK);
    h.tick(1);
    h.invoke_store(false, 2030);
    h.tick(1);
    h.invoke_store(true, 2030);

    // Out-of-range site refused immediately with LandingAborted.
    const KilnVec3 too_far{15.0, 0.0, 20.0};
    CHECK(flight_land(kOwner, &auth, &too_far, &st) == KILN_OK && st.result == KILN_FLIGHT_LANDING_ABORTED);

    // Valid site 1.5 m horizontally, 6 m below.
    const KilnVec3 site{11.5, 0.0, 20.0};
    CHECK(flight_land(kOwner, &auth, &site, &st) == KILN_OK && st.result == KILN_FLIGHT_ACCEPTED &&
          st.phase == KILN_FLIGHT_LANDING);

    // Tick 1: verifies placement volume excludes entity 2030 and uses the scaled half width, 0.22 m!
    h.tick(1);
    CHECK(h.last_volume_excluded == 2030);
    CHECK(std::abs(h.last_volume_half_extents.x - 0.22) < 0.01);
    CHECK(h.emitted.empty());
    h.invoke_store(true, 2030);

    // Transient obstruction for 1 s (< 2 s): holds hover safely, then clears and resumes!
    h.volume_clear = false;
    for (int i = 0; i < 6; ++i) {
        h.tick(1, 10);  // 6 * 10/60 = 1 s
        h.invoke_store(true, 2030);
    }
    CHECK(h.inspect(auth).phase == KILN_FLIGHT_LANDING);
    h.volume_clear = true;

    // Move over site inside release window (height 0.01 m -> tests floor-contact fix!) and slow to <= 0.35 m/s.
    pw.position = {11.5, 0.01, 20.0};
    pw.velocity = {0, -0.1f, 0};
    h.tick(1);
    CHECK(h.emitted.size() == 1 && h.emitted[0].name == "StopFlyingEvent" && h.emitted[0].target == 2030);

    // Next tick records stop_sent: velocity store MUST NOT overwrite registers during touchdown!
    pw.action_active = true;  // 2.5 s authored touchdown animation playing
    h.tick(1);
    const auto untouched = h.invoke_store(true, 2030, {1.25f, -2.5f, 0.5f});
    CHECK(untouched.velocity.x == 1.25f && untouched.velocity.y == -2.5f && untouched.velocity.z == 0.5f);
    CHECK(flight_owns_body(2030));  // still owned during touchdown so ground drive does not interfere

    // Wait 2.5 s (> old 2 s timeout, < 5 s touchdown action timeout): must NOT abort!
    h.tick(15, 10);  // 15 * 10/60 = 2.5 s
    CHECK(h.inspect(auth).phase == KILN_FLIGHT_LANDING);
    CHECK(h.emitted.size() == 1);  // never emits a duplicate StopFlyingEvent

    // Touchdown completes with 0.28 m root-motion drift: confirms Grounded!
    pw.action_active = false;
    pw.actor_flags = kReadyBit | kGroundedBit;
    pw.position = {11.78, 0.0, 20.0};
    h.tick(1);
    const auto grounded = h.inspect(auth);
    CHECK(grounded.phase == KILN_FLIGHT_GROUNDED && grounded.result == KILN_FLIGHT_ACCEPTED);
    CHECK(!flight_owns_body(2030));  // handed cleanly back to ground drive

    // Post-landing ground jump (!flying && !grounded): MUST keep Grounded, NEVER latch LostAuthority!
    pw.actor_flags = kReadyBit;
    h.tick(5);
    CHECK(h.inspect(auth).phase == KILN_FLIGHT_GROUNDED);
    CHECK(flight_start(kOwner, &auth, &prof, &st) == KILN_OK && st.result == KILN_FLIGHT_NOT_READY);

    // Back on feet: re-takeoff on the SAME lease transition succeeds!
    pw.actor_flags = kReadyBit | kGroundedBit;
    CHECK(flight_start(kOwner, &auth, &prof, &st) == KILN_OK && st.result == KILN_FLIGHT_ACCEPTED &&
          st.phase == KILN_FLIGHT_TAKING_OFF);

    // Abort tests: persistent obstruction (>= 2 s) and unconsumed StopFlyingEvent (>= 2 s with !action).
    auto& ab = h.add_entity(2031, 2);
    ab.position = {0, 0.4, 0};
    ab.velocity = {};
    const auto ab_lease = h.grant_lease(2031);
    const auto ab_auth = h.authority_of(ab_lease);
    CHECK(flight_start(kOwner, &ab_auth, &prof, &st) == KILN_OK);
    h.tick(1);
    h.invoke_store(false, 2031);
    h.tick(1);
    h.invoke_store(true, 2031);
    const KilnVec3 ab_site{0, 0, 0};
    h.volume_clear = false;
    CHECK(flight_land(kOwner, &ab_auth, &ab_site, &st) == KILN_OK && st.phase == KILN_FLIGHT_LANDING);
    for (int i = 0; i < 13; ++i) {
        h.tick(1, 10);  // > 2 s obstructed
        h.invoke_store(true, 2031);
    }
    const auto obs_abort = h.inspect(ab_auth);
    CHECK(obs_abort.phase == KILN_FLIGHT_AIRBORNE && obs_abort.result == KILN_FLIGHT_LANDING_ABORTED);

    // Unconsumed StopFlyingEvent (flying && !action for >= 2 s) aborts back to Airborne and re-arms witness.
    h.volume_clear = true;
    h.emitted.clear();
    CHECK(flight_land(kOwner, &ab_auth, &ab_site, &st) == KILN_OK && st.phase == KILN_FLIGHT_LANDING);
    h.tick(1);
    CHECK(h.emitted.size() == 1 && h.emitted[0].name == "StopFlyingEvent");
    h.tick(13, 10);  // tick 1 records stop_sent_ns; 12 ticks later is 1.999999992 s (< 2 s)
    CHECK(h.inspect(ab_auth).phase == KILN_FLIGHT_LANDING);
    h.tick(1, 10);   // > 2 s while flying && !action -> aborts cleanly
    const auto stop_abort = h.inspect(ab_auth);
    CHECK(stop_abort.phase == KILN_FLIGHT_AIRBORNE && stop_abort.result == KILN_FLIGHT_LANDING_ABORTED);
    // Neutral witness re-arms on the next tick so hover recovers seamlessly.
    h.tick(1);
    h.invoke_store(false, 2031);
    h.tick(1);
    h.invoke_store(true, 2031);
    CHECK(h.drive(ab_auth, {1, 0, 0}) == KILN_FLIGHT_ACCEPTED);
}

// 5. Authority, driver loss, lifetime ledger ABA, and guarded S4 ridden-flight path
void test_authority_driver_loss_and_ridden_gate() {
    Harness h;
    CHECK(h.register_flight());
    auto& mount = h.add_entity(2040, 5);
    mount.position = {0, 12.0, 0};
    const auto prof = h.hover_profile(6, 4, 20, 24);
    const auto ride_lease = h.grant_lease(2040, KILN_CONTROL_ROLE_RIDDEN, kOwner);
    const auto ride_auth = h.authority_of(ride_lease);
    KilnFlightState st{}; st.size = sizeof st;

    // With "riding": {"playerFlight": false} ControlRole.Ridden MUST fail closed everywhere.
    h.riding_bits = KILN_WORLD_RIDING_CARRY;
    CHECK(flight_start(kOwner, &ride_auth, &prof, &st) == KILN_OK && st.result == KILN_FLIGHT_NO_AUTHORITY);
    CHECK(h.drive(ride_auth, {1, 0, 0}) == KILN_FLIGHT_NO_AUTHORITY);
    CHECK(h.inspect(ride_auth).result == KILN_FLIGHT_NO_AUTHORITY);
    const KilnVec3 site{0, 0, 0};
    CHECK(flight_land(kOwner, &ride_auth, &site, &st) == KILN_OK && st.result == KILN_FLIGHT_NO_AUTHORITY);

    // The switches on (the default): a Ridden lease starts, arms and steers, and stops the moment one reads off.
    h.riding_bits = KILN_WORLD_RIDING_CARRY | KILN_WORLD_RIDING_FLIGHT;
    CHECK(flight_start(kOwner, &ride_auth, &prof, &st) == KILN_OK && st.result == KILN_FLIGHT_ACCEPTED &&
          st.phase == KILN_FLIGHT_AIRBORNE);
    h.tick(1);
    h.invoke_store(false, 2040);
    h.tick(1);
    h.invoke_store(true, 2040);
    CHECK(h.drive(ride_auth, {1, 0, 0}) == KILN_FLIGHT_ACCEPTED);
    h.tick(1, 6);
    const auto ridden_v = h.invoke_store(true, 2040, {99, 99, 99});
    CHECK(std::abs(ridden_v.velocity.x - 2.0f) < 0.01f && std::abs(ridden_v.velocity.y) < 0.01f);

    // Mid-flight switch off: immediate fail-closed refusal in velocity_store, DriveFlight, InspectFlight, and flight_pre!
    h.riding_bits = KILN_WORLD_RIDING_FLIGHT;
    const auto blocked = h.invoke_store(true, 2040, {9, 9, 9});
    CHECK(blocked.velocity.x == 9 && blocked.velocity.y == 9 && blocked.velocity.z == 9);
    CHECK(h.drive(ride_auth, {1, 0, 0}) == KILN_FLIGHT_NO_AUTHORITY);
    CHECK(h.inspect(ride_auth).result == KILN_FLIGHT_NO_AUTHORITY);
    h.tick(1);
    CHECK(!flight_owns_body(2040));

    // Switches on again; airborne driver loss (lease release at altitude): zero StopFlyingEvent at altitude!
    h.riding_bits = KILN_WORLD_RIDING_CARRY | KILN_WORLD_RIDING_FLIGHT;
    h.emitted.clear();
    CHECK(flight_start(kOwner, &ride_auth, &prof, &st) == KILN_OK && st.result == KILN_FLIGHT_ACCEPTED);
    h.tick(1);
    h.invoke_store(false, 2040);
    h.tick(1);
    CHECK(h.broker.release(kOwner, ride_lease.lease) == KILN_OK);
    CHECK(h.drive(ride_auth, {1, 0, 0}) == KILN_FLIGHT_NO_AUTHORITY);
    CHECK(h.inspect(ride_auth).phase == KILN_FLIGHT_LOST_AUTHORITY);
    const auto after_release = h.invoke_store(true, 2040, {3, 4, 5});
    CHECK(after_release.velocity.x == 3 && after_release.velocity.y == 4 && after_release.velocity.z == 5);
    h.tick(2);
    CHECK(h.emitted.empty());  // releasing at altitude never injects StopFlyingEvent
    CHECK(!flight_owns_body(2040));

    // Lifetime ledger ABA incarnation swap: immediate fail-closed before Pre runs!
    auto& aba = h.add_entity(2041, 10);
    aba.position = {0, 10, 0};
    const auto aba_lease = h.grant_lease(2041, KILN_CONTROL_ROLE_PET_FOLLOW, kOwner);
    const auto aba_auth = h.authority_of(aba_lease);
    CHECK(flight_start(kOwner, &aba_auth, &prof, &st) == KILN_OK && st.result == KILN_FLIGHT_ACCEPTED);
    h.tick(1);
    h.invoke_store(false, 2041);
    h.tick(1);
    aba.incarnation = 11;  // entity ID reused by another entity between ticks
    CHECK(h.drive(aba_auth, {1, 0, 0}) == KILN_FLIGHT_NO_AUTHORITY);
    const auto aba_store = h.invoke_store(true, 2041, {8, 8, 8});
    CHECK(aba_store.velocity.x == 8 && aba_store.velocity.y == 8 && aba_store.velocity.z == 8);
    h.tick(1);
    CHECK(!flight_owns_body(2041));

    // External kFlying knock-out in midair -> LostAuthority; flight_runtime_allowed() off -> Unavailable & Policy cap.
    auto& ko = h.add_entity(2042, 12);
    ko.position = {0, 10, 0};
    const auto ko_lease = h.grant_lease(2042, KILN_CONTROL_ROLE_PET_FOLLOW, kOwner);
    const auto ko_auth = h.authority_of(ko_lease);
    CHECK(flight_start(kOwner, &ko_auth, &prof, &st) == KILN_OK);
    h.tick(1);
    h.invoke_store(false, 2042);
    h.tick(1);
    ko.actor_flags = kReadyBit;  // kFlying lost externally in midair
    h.tick(1);
    const auto lost = h.inspect(ko_auth);
    CHECK(lost.phase == KILN_FLIGHT_LOST_AUTHORITY && lost.result == KILN_FLIGHT_NO_AUTHORITY);
    CHECK(!flight_owns_body(2042));

    // Runtime ledger loss -> Unavailable + KILN_CAP_REASON_POLICY.
    g_ledger_ready = false;
    h.tick(1);
    CHECK(g_last_flight_cap == KILN_CAP_REASON_POLICY);
    CHECK(flight_start(kOwner, &ko_auth, &prof, &st) == KILN_OK && st.result == KILN_FLIGHT_UNAVAILABLE);
}

// The world, generated calls and subscriptions are a single admission decision.
void test_dependency_loss_and_registration_rollback() {
    {
        Harness h;
        CHECK(h.register_flight());
        h.tick();
        CHECK(h.invoke_store(false, 1111).velocity.x == 99 && h.current_entity_calls == 0);
        h.unavailable_cap = "queries.placement_exclusions";
        h.tick();
        CHECK(g_last_flight_cap == KILN_CAP_REASON_NONE && g_last_landing_cap != KILN_CAP_REASON_NONE);
        h.unavailable_cap = "queries.voxel_ray";
        h.tick();
        CHECK(g_last_flight_cap != KILN_CAP_REASON_NONE && g_last_landing_cap != KILN_CAP_REASON_NONE);
        h.unavailable_cap = {};
        h.tick();
        CHECK(g_last_flight_cap == KILN_CAP_REASON_NONE && g_last_landing_cap == KILN_CAP_REASON_NONE);
        flight_reset_for_test();
        CHECK(!h.program_each && !h.taps[0].fn && !h.taps[1].fn);
        CHECK(h.register_flight());
    }
    for (int missing = 0; missing < 8; ++missing) {
        Harness h;
        switch (missing) {
            case 0: h.world_api.header.size = offsetof(KilnWorldApi, template_component); break;
            case 1: h.world_caps &= ~KILN_WORLD_CAP_MULTI_EVENTS; break;
            case 2: h.gf_api.call = nullptr; break;
            case 3: h.gf_api.unsubscribe = nullptr; h.refuse_neutral = true; break;
            case 4: h.missing_hash = "Velocity"; break;
            case 5: h.fail_slot = true; break;
            case 6: h.refuse_neutral = true; break;
            case 7: h.missing_hash = "ActorInput"; break;
        }
        CHECK(!h.register_flight());
        CHECK(!h.program_each && !h.taps[0].fn && !h.taps[1].fn);
        h.gf_api.unsubscribe = &Harness::unsubscribe;
    }
    {
        Harness h;
        h.add_entity(2050);
        auto a = h.authority_of(h.grant_lease(2050));
        const KilnVec3 site{};
        KilnFlightState s{}; s.size = sizeof s;
        CHECK(h.inspect(a).result == KILN_FLIGHT_UNAVAILABLE);
        CHECK(flight_land(kOwner, &a, &site, &s) == KILN_OK && s.result == KILN_FLIGHT_UNAVAILABLE);
    }
    {
        Harness h;
        CHECK(h.register_flight());
        h.current_entity_state = KILN_GF_STATE_FAULTED;
        h.tick();
        CHECK(g_last_flight_cap == KILN_CAP_REASON_FAULTED);
        CHECK(g_last_profiles_cap == KILN_CAP_REASON_FAULTED && g_last_landing_cap == KILN_CAP_REASON_FAULTED);
    }
}

KilnFlightAuthority armed(Harness& h, KilnEntity id, bool momentum = false) {
    auto a = h.authority_of(h.grant_lease(id));
    const auto profile = momentum ? h.momentum_profile() : h.hover_profile();
    KilnFlightState s{}; s.size = sizeof s;
    CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
    h.tick();
    h.invoke_store(false, id);
    h.tick();
    h.invoke_store(false, id);
    CHECK(h.inspect(a).result == KILN_FLIGHT_ACCEPTED);
    return a;
}

void test_flight_ledger_gate() {
    FlightGate gate;
    CHECK(!gate.scripted());
    for (bool production : {false, true}) for (bool marker : {false, true}) {
        for (bool session : {false, true}) for (bool ready : {true, false}) {
            g_ledger_ready = ready;
            g_lab_session = session;
            g_ready_calls = g_lab_calls = 0;
            gate.refresh(&ledger, marker, lab_available, production);
            CHECK(gate.scripted() == (ready && (production || (marker && session))));
            CHECK(g_ready_calls == 1 && g_lab_calls == (ready && marker ? 1 : 0));
        }
    }
    gate.refresh(nullptr, true, lab_available);
    CHECK(!gate.scripted());

    Harness h;
    CHECK(h.register_flight());
    auto& body = h.add_entity(2080);
    const auto a = armed(h, 2080);
    CHECK(body.ai_off && !body.steering);
    const int sampled = g_ready_calls;
    g_ledger_ready = false;
    // Before the next Pre the cached permission is still on. The per-write identity check refuses the tap.
    CHECK(flight_runtime_allowed() && h.invoke_store(false, 2080).velocity.x == 99);
    CHECK(g_ready_calls == sampled);
    h.tick();
    CHECK(g_ready_calls == sampled + 1 && g_lab_calls == 0);
    CHECK(!flight_runtime_allowed() && !flight_owns_body(2080));
    CHECK(g_last_flight_cap == KILN_CAP_REASON_POLICY && g_last_profiles_cap == KILN_CAP_REASON_POLICY);
    CHECK(h.drive(a, {1, 0, 0}) == KILN_FLIGHT_UNAVAILABLE);
    CHECK(h.broker.release(kOwner, a.lease) == KILN_OK);
    h.tick();
    CHECK(body.exists && !body.steering && h.emitted.empty());
    g_ledger_ready = true;
    h.tick(6);
    CHECK(body.exists && body.steering && !body.ai_off && h.emitted.empty());
    CHECK(!flight_owns_body(2080));

    auto& replaced = h.add_entity(2081);
    const auto old = armed(h, 2081);
    g_ledger_ready = false;
    h.tick();
    CHECK(h.broker.release(kOwner, old.lease) == KILN_OK);
    ++replaced.incarnation;
    g_ledger_ready = true;
    h.tick(6);
    // Even a queued release may not put the old steering or AI on another incarnation.
    CHECK(replaced.exists && !replaced.steering && replaced.ai_off && h.emitted.empty());
    CHECK(h.inspect(old).result == KILN_FLIGHT_NO_AUTHORITY);
}

void test_idle_interrupt_and_renewal() {
    for (int loss = 0; loss < 8; ++loss) {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(2051);
        const auto a = armed(h, 2051);
        CHECK(h.drive(a, {1, 0, 0}) == KILN_FLIGHT_ACCEPTED);
        h.tick(1, 6);
        CHECK(body.read_input_world_move().x == 1);
        body.velocity = h.invoke_store(true, 2051).velocity;
        CHECK(body.velocity.x == 2);
        switch (loss) {
            case 0: break; // no refresh
            case 1: h.taps[0].disabled(501, h.taps[0].user); break;
            case 2: g_ledger_ready = false; refresh_gates(); break;
            case 3: h.program_state_val = KILN_PROGRAM_PENDING; break;
            case 4: body.has_dynamic = false; break;
            case 5: body.actor_flags = kReadyBit; break;
            case 6: body.actor_flags = kReadyBit | kGroundedBit; break; // no controlled touchdown
            case 7: body.input_size = g_layout.input_size - 1; break;
        }
        if (loss == 1 || loss == 2) {
            CHECK(!flight_owns_body(2051));
            CHECK(h.invoke_store(true, 2051).velocity.x == 99);
        }
        h.tick(1, 6);
        if (loss == 2) {
            // With no identity the broker cannot write even a stop. It must expire the input on recovery.
            CHECK(h.inspect(a).result == KILN_FLIGHT_UNAVAILABLE);
            g_ledger_ready = true;
            h.tick();
            CHECK(h.inspect(a).result == KILN_FLIGHT_NOT_STARTED);
        }
        CHECK(body.read_input_world_move().x == 0);
        CHECK(h.emitted.empty());
        if (!loss) {
            CHECK(h.invoke_store(false, 2051).velocity.x == 0);
            CHECK(h.inspect(a).result == KILN_FLIGHT_ACCEPTED);
        } else {
            CHECK(!flight_owns_body(2051));
            CHECK(h.invoke_store(false, 2051).velocity.x == 99);
            if (loss >= 4) {
                CHECK(h.inspect(a).result == KILN_FLIGHT_NO_AUTHORITY);
                CHECK(h.drive(a, {}) == KILN_FLIGHT_NO_AUTHORITY);
            }
        }
        if (loss == 3) {
            h.program_state_val = KILN_PROGRAM_ACTIVE;
            h.tick();
            CHECK(h.inspect(a).result == KILN_FLIGHT_NOT_STARTED);
        }
    }
    Harness h;
    CHECK(h.register_flight());
    auto& body = h.add_entity(2052);
    const auto a = armed(h, 2052, true);
    body.velocity = {6, 0, 0};
    h.tick(1, 6);
    CHECK(std::abs(h.invoke_store(false, 2052).velocity.x - 5.8f) < 0.01f);
    const auto rider = h.grant_lease(2052, KILN_CONTROL_ROLE_RIDDEN, kOther);
    CHECK(h.inspect(a).result == KILN_FLIGHT_NO_AUTHORITY);
    CHECK(h.broker.release(kOther, rider.lease) == KILN_OK);
    h.tick();
    KilnControlState renewed{}; renewed.size = sizeof renewed;
    CHECK(h.broker.query(a.lease, &renewed) == KILN_OK && renewed.transition_sequence != a.transition_sequence);
    const auto next = h.authority_of(renewed);
    CHECK(h.drive(a, {}) == KILN_FLIGHT_NO_AUTHORITY);
    CHECK(h.inspect(next).result == KILN_FLIGHT_NOT_STARTED);
    const auto hover = h.hover_profile();
    KilnFlightState s{}; s.size = sizeof s;
    CHECK(flight_start(kOwner, &next, &hover, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
    CHECK(h.drive(next, {}) == KILN_FLIGHT_NOT_READY);
    h.tick();
    h.invoke_store(false, 2052);
    h.tick();
    CHECK(h.drive(next, {}) == KILN_FLIGHT_ACCEPTED);
}

void test_landing_requires_current_evidence() {
    const KilnVec3 site{};
    KilnFlightState s{}; s.size = sizeof s;
    {
        Harness h;
        h.missing_landing_feature = "qualified/queries.collider_residency";
        CHECK(h.register_flight());
        h.add_entity(2057).position = {0, 0.4, 0};
        const auto a = armed(h, 2057);
        CHECK(flight_land(kOwner, &a, &site, &s) == KILN_OK && s.result == KILN_FLIGHT_UNAVAILABLE);
        h.tick();
        CHECK(h.emitted.empty() && h.inspect(a).phase == KILN_FLIGHT_AIRBORNE);
    }
    for (int loss = 0; loss < 8; ++loss) {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(2053);
        body.position = {0, 0.4, 0};
        const auto a = armed(h, 2053, loss % 2);
        CHECK(flight_land(kOwner, &a, &site, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
        switch (loss) {
            case 0: body.has_velocity = false; break;
            case 1: body.velocity.y = NAN; break;
            case 2: body.action_active = true; break;
            case 3: h.volume_written = 1; break;
            case 4: body.actor_flags = kReadyBit | kGroundedBit; break;
            case 5: body.position.y = NAN; break;
            case 6: h.floor_y = -0.32; break; // actual drop exceeds the 0.63 m release limit
            case 7: h.fail_input_write = true; break;
        }
        h.tick();
        CHECK(h.emitted.empty());
        if (loss == 4) CHECK(h.inspect(a).phase != KILN_FLIGHT_GROUNDED);
        if (loss == 7) {
            h.invoke_store(false, 2053);
            h.fail_input_write = false;
            h.tick();
            CHECK(h.emitted.empty()); // no input, no new neutral witness
        }
    }
    for (int loss = 0; loss < 5; ++loss) {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(2054);
        body.position = {0, 0.4, 0};
        const auto a = armed(h, 2054, loss % 2);
        CHECK(flight_land(kOwner, &a, &site, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
        h.tick();
        CHECK(h.emitted.size() == 1);
        CHECK(h.invoke_store(false, 2054).velocity.x == 99); // stop already enqueued in this step
        body.actor_flags = kReadyBit | kGroundedBit;
        body.position.y = 0;
        switch (loss) {
            case 0: body.action_active = true; break;
            case 1: body.collider_result_set = false; break;
            case 2: body.collider_ground_distance = 3; break;
            case 3: body.velocity.x = 2; break;
            case 4: h.volume_clear = false; break;
        }
        h.tick();
        // Once the engine stands the landing is done: only a running action holds it. No second check of the place,
        // the contact, the speed or the box.
        if (loss == 0) {
            CHECK(h.inspect(a).phase == KILN_FLIGHT_LANDING && flight_owns_body(2054));
            body.action_active = false;
            h.tick();
        }
        CHECK(h.inspect(a).phase == KILN_FLIGHT_GROUNDED && !flight_owns_body(2054));
    }
    {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(2056);
        body.position = {0, 0.4, 0};
        const auto a = armed(h, 2056);
        CHECK(flight_land(kOwner, &a, &site, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
        h.tick();
        CHECK(h.emitted.size() == 1);
        body.action_active = true;
        h.tick(27, 12);
        CHECK(h.inspect(a).phase == KILN_FLIGHT_TIMED_OUT);
        CHECK(h.invoke_store(false, 2056).velocity.x == 99);
    }
    Harness h;
    CHECK(h.register_flight());
    auto& body = h.add_entity(2055);
    body.position = {0, 0.4, 0};
    const auto a = armed(h, 2055);
    CHECK(flight_land(kOwner, &a, &site, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
    h.volume_clear = false;
    for (int i = 0; i < 11; ++i) {
        h.tick(1, 12);
        h.invoke_store(false, 2055);
    }
    CHECK(h.inspect(a).result == KILN_FLIGHT_LANDING_ABORTED);
    body.actor_flags = kReadyBit;
    h.tick();
    CHECK(h.inspect(a).result == KILN_FLIGHT_NO_AUTHORITY);
}
// ---- 0.2.0-dev.33.28: players fly on a creature --------------------------------------------------------------------------------
constexpr uint32_t kBothSwitches = KILN_WORLD_RIDING_CARRY | KILN_WORLD_RIDING_FLIGHT;

bool said(const std::string& text, const char* part) { return text.find(part) != std::string::npos; }

// A flying body under a fresh flight, one server step in: no store has run yet.
KilnFlightAuthority flying(Harness& h, KilnEntity id, const KilnFlightProfile& profile, uint32_t role = KILN_CONTROL_ROLE_PET_FOLLOW) {
    const auto a = h.authority_of(h.grant_lease(id, role));
    KilnFlightState s{}; s.size = sizeof s;
    CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
    h.tick();
    return a;
}

void test_player_flight_switch_and_limits() {
    {
        // The landing no longer waits for qualified shape registration.
        Harness h;
        h.missing_landing_feature = "qualified/queries.collider_registration";
        CHECK(h.register_flight());
        h.tick();
        CHECK(g_last_landing_cap == KILN_CAP_REASON_NONE && h.events_out_count >= 2);
        CHECK(said(g_last_landing_text, "registered-collider clearance"));
    }
    {
        Harness h;
        CHECK(h.register_flight());
        h.tick();
        CHECK(g_last_ridden_cap == KILN_CAP_REASON_NONE && said(g_last_ridden_text, "playerFlight"));
        h.riding_bits = KILN_WORLD_RIDING_CARRY;
        h.tick();
        CHECK(g_last_ridden_cap == KILN_CAP_REASON_POLICY && said(g_last_ridden_text, "playerFlight") &&
              !said(g_last_ridden_text, "playerCarry"));
        h.riding_bits = KILN_WORLD_RIDING_FLIGHT;
        h.tick();
        CHECK(g_last_ridden_cap == KILN_CAP_REASON_POLICY && said(g_last_ridden_text, "playerCarry"));
        h.riding_bits = kBothSwitches;
        h.unavailable_cap = "attachments.player";
        h.tick();
        CHECK(g_last_ridden_cap != KILN_CAP_REASON_NONE && said(g_last_ridden_text, "attachments.player"));
        CHECK(g_last_flight_cap == KILN_CAP_REASON_NONE);
        h.unavailable_cap = "queries.voxel_ray";
        h.tick();
        CHECK(g_last_ridden_cap != KILN_CAP_REASON_NONE && said(g_last_ridden_text, "creature_control.flight"));
        h.unavailable_cap = {};
        h.tick();
        CHECK(g_last_ridden_cap == KILN_CAP_REASON_NONE);
    }
    // No table, or one too short for riding(): no player flies, and flight without a player goes on working.
    for (int broken = 0; broken < 2; ++broken) {
        Harness h;
        if (broken == 0) h.airborne_published = false;
        else h.airborne_api.header.size = offsetof(KilnWorldAirborneInternalApi, riding);
        CHECK(h.register_flight());
        h.add_entity(3000);
        h.add_entity(3001);
        const auto pet = h.authority_of(h.grant_lease(3000));
        const auto ridden = h.authority_of(h.grant_lease(3001, KILN_CONTROL_ROLE_RIDDEN));
        const auto profile = h.hover_profile();
        KilnFlightState s{}; s.size = sizeof s;
        CHECK(flight_start(kOwner, &pet, &profile, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
        CHECK(flight_start(kOwner, &ridden, &profile, &s) == KILN_OK && s.result == KILN_FLIGHT_NO_AUTHORITY);
        h.tick();
        CHECK(g_last_flight_cap == KILN_CAP_REASON_NONE && g_last_ridden_cap == KILN_CAP_REASON_SERVICE_MISSING);
    }
    {
        // Kiln has no limit of its own on speed, sink rate or height; a value must be above zero.
        Harness h;
        CHECK(h.register_flight());
        h.add_entity(3002);
        const auto a = h.authority_of(h.grant_lease(3002));
        KilnFlightState s{}; s.size = sizeof s;
        for (const float bad : {0.0f, -1.0f, NAN, INFINITY}) {
            auto p = h.hover_profile();
            p.horizontal_mps = bad;
            CHECK(flight_start(kOwner, &a, &p, &s) == KILN_ERR_INVALID_ARGUMENT);
            auto m = h.momentum_profile();
            m.turn_degrees_per_second = bad;
            CHECK(flight_start(kOwner, &a, &m, &s) == KILN_ERR_INVALID_ARGUMENT);
        }
        auto p = h.momentum_profile(200, 50, 500, INFINITY, 500, 5000);
        CHECK(flight_start(kOwner, &a, &p, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
    }
}

void plane(Harness& h, double degrees, int eighth);

void test_velocity_orders() {
    {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3010);
        body.position = {0, 30, 0};
        const auto a = flying(h, 3010, h.hover_profile());
        // Accepted before any store has run, written from the first one as it is, whichever the engine takes.
        CHECK(h.fly(a, {90, -40, 0}, {0, 0, 1}) == KILN_FLIGHT_ACCEPTED);
        h.voxel_hit = false;  // no known floor: a velocity order needs none
        h.tick();
        auto wrote = h.invoke_store(true, 3010);
        CHECK(wrote.velocity.x == 90 && wrote.velocity.y == -40 && wrote.velocity.z == 0);
        const auto move = body.read_input_world_move();
        CHECK(move.x > 0.9f && move.y < -0.4f && move.z == 0);  // the direction, for the engine's own animation choice
        float look[3]{};
        std::memcpy(look, body.input_bytes.data() + g_layout.input_look, sizeof look);
        CHECK(look[0] == 0 && look[2] == 1);
        CHECK(h.fly(a, {-3, 1, 2}) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        wrote = h.invoke_store(false, 3010);
        CHECK(wrote.velocity.x == -3 && wrote.velocity.y == 1 && wrote.velocity.z == 2);

        // The last order of a step wins, whichever drive it came through.
        h.voxel_hit = true;
        h.tick();
        h.invoke_store(true, 3010);
        CHECK(h.fly(a, {50, 0, 0}) == KILN_FLIGHT_ACCEPTED);
        CHECK(h.drive(a, {0, 0, 1}) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        CHECK(h.invoke_store(true, 3010).velocity.x != 50);
        CHECK(h.drive(a, {0, 0, 1}) == KILN_FLIGHT_ACCEPTED);
        CHECK(h.fly(a, {50, 0, 0}) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        CHECK(h.invoke_store(true, 3010).velocity.x == 50);
    }
    // Not refreshed: the mode takes over from the measured velocity, without a jump down to its own limits.
    for (const bool momentum : {false, true}) {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3011);
        body.position = {0, 20, 0};
        const auto a = flying(h, 3011, momentum ? h.momentum_profile() : h.hover_profile());
        CHECK(h.fly(a, {90, -40, 0}) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        body.velocity = h.invoke_store(true, 3011).velocity;
        h.tick();  // the order of the step before still counts once
        body.velocity = h.invoke_store(true, 3011).velocity;
        h.tick(1, 6);
        const auto first = h.invoke_store(true, 3011).velocity;
        if (momentum) CHECK(first.x > 89 && first.x < 90);  // coasts
        else CHECK(first.x > 85 && first.x < 89.5f && first.y > -40 && first.y < -37);  // brakes within its profile
        for (int i = 0; i < 100; ++i) {
            body.velocity = h.invoke_store(true, 3011).velocity;
            h.tick(1, 12);
        }
        const auto speed = std::hypot(body.velocity.x, body.velocity.z);
        CHECK(momentum ? speed > 40 && speed < 60 : speed <= 6.01f);  // coasting at 2 m/s2 from 90; hover has stopped
    }
    {
        Harness h;
        CHECK(h.register_flight());
        h.add_entity(3012).position = {0, 20, 0};
        h.add_entity(3013);
        const auto a = flying(h, 3012, h.hover_profile());
        const auto other = h.authority_of(h.grant_lease(3013));
        CHECK(h.fly(other, {1, 0, 0}) == KILN_FLIGHT_NOT_STARTED);
        CHECK(h.fly(a, {1, 0, 0}, {1, 0, 0}, kOther) == KILN_FLIGHT_NO_AUTHORITY);
        KilnFlightVelocity q{};
        q.size = sizeof q;
        q.authority = a;
        uint32_t res = 99;
        q.velocity_y = NAN;
        CHECK(flight_submit_velocity(kOwner, &q, &res) == KILN_ERR_INVALID_ARGUMENT);
        q.velocity_y = 0, q.look_x = INFINITY;
        CHECK(flight_submit_velocity(kOwner, &q, &res) == KILN_ERR_INVALID_ARGUMENT);
        q.look_x = 0, q.flags = 1;  // an attitude of zeros
        CHECK(flight_submit_velocity(kOwner, &q, &res) == KILN_ERR_INVALID_ARGUMENT);
        q.flags = 0, q.size = offsetof(KilnFlightVelocity, pivot) - 4;  // shorter than any build had it
        CHECK(flight_submit_velocity(kOwner, &q, &res) == KILN_ERR_INVALID_ARGUMENT);
    }
    {
        // Lift: an order given during the engine's sequence is the first one used in the air.
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3014);
        body.actor_flags = kReadyBit | kGroundedBit;
        body.position = {0, 0, 0};
        const auto a = h.authority_of(h.grant_lease(3014));
        const auto profile = h.hover_profile();
        CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).phase == KILN_FLIGHT_TAKING_OFF);
        CHECK(h.fly(a, {2, 7, 3}) == KILN_FLIGHT_ACCEPTED);
        CHECK(h.drive(a, {1, 0, 0}) == KILN_FLIGHT_NOT_READY);
        h.tick();
        CHECK(h.emitted.size() == 1 && h.emitted[0].name == "StartFlyingEvent");
        body.action_active = true;
        h.tick(30);
        body.actor_flags = kReadyBit | kFlyingBit;
        body.action_active = false;
        body.position.y = 3;
        h.tick();
        const auto wrote = h.invoke_store(true, 3014);
        CHECK(wrote.velocity.x == 2 && wrote.velocity.y == 7 && wrote.velocity.z == 3);
    }
}

// A ground order (KILN_FLIGHT_VELOCITY_ON_GROUND): the way over the ground as ordered, the height from the ground. The
// body of these tests is 0.6 m wide, 1.8 m high, steps up 0.6 m and stands on 45 degrees.
struct Walker {
    Harness h;
    FakeEntity* body = nullptr;
    KilnFlightAuthority a{};
    KilnEntity id;
    explicit Walker(KilnEntity who, float width = 0.6f) : id(who) {
        CHECK(h.register_flight());
        h.solid_inside = true;
        body = &h.add_entity(id);
        body->collider_width = width;
        body->position = {0, 0.1f, 0};
        a = flying(h, id, h.hover_profile());
    }
    FlightVector step(FlightVector v) {
        CHECK(h.walk(a, v) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        return h.invoke_store(true, id).velocity;
    }
    uint32_t state() { return h.read(a).walk; }
};

void test_ground_order_on_level_and_uneven_ground() {
    {
        Walker w(3600);
        auto v = w.step({6, 9, -2});  // the ordered height counts for nothing
        CHECK(v.x == 6 && v.y == 0 && v.z == -2 && w.state() == KILN_FLIGHT_WALK_ON_GROUND);
        CHECK(w.h.read(w.a).commanded[1] == 0);
        v = w.step({});
        CHECK(v.x == 0 && v.y == 0 && v.z == 0 && w.state() == KILN_FLIGHT_WALK_ON_GROUND);
        // A plain velocity order says nothing about the ground, and flies as given.
        CHECK(w.h.fly(w.a, {6, 9, 0}) == KILN_FLIGHT_ACCEPTED);
        w.h.tick();
        v = w.h.invoke_store(true, w.id).velocity;
        CHECK(v.x == 6 && v.y == 9 && w.state() == KILN_FLIGHT_WALK_NONE);
    }
    {
        Walker w(3601);  // high up: it comes down, on its way
        w.body->position = {0, 12, 0};
        auto v = w.step({6, 9, 0});
        CHECK(v.x == 6 && v.y < -3.9f && v.y > -8.1f && w.state() == KILN_FLIGHT_WALK_COMING_DOWN);
        v = w.step({});
        CHECK(v.x == 0 && v.y < -0.5f && w.state() == KILN_FLIGHT_WALK_COMING_DOWN);
    }
    {
        Walker w(3602);  // a step of 0.5 m: up before the front reaches it
        w.h.floor_at = [](double x, double, double* y) { return *y = x > 0.4 ? 0.5 : 0, true; };
        auto v = w.step({6, 0, 0});
        CHECK(v.x == 6 && v.y > 1 && w.state() == KILN_FLIGHT_WALK_ON_GROUND);
        w.body->position = {0.6f, 0.6f, 0};  // on it
        v = w.step({6, 0, 0});
        CHECK(v.x == 6 && std::abs(v.y) < 0.01f && w.state() == KILN_FLIGHT_WALK_ON_GROUND);
    }
    {
        Walker w(3603);  // a step down of 0.5 m is walked down, not flown over
        w.h.floor_at = [](double x, double, double* y) { return *y = x > 0.4 ? -0.5 : 0, true; };
        auto v = w.step({6, 0, 0});
        CHECK(v.x == 6 && v.y == 0 && w.state() == KILN_FLIGHT_WALK_ON_GROUND);
        w.body->position = {0.5f, 0.1f, 0};
        v = w.step({6, 0, 0});
        CHECK(v.x == 6 && v.y < -1 && w.state() == KILN_FLIGHT_WALK_ON_GROUND);
    }
    {
        Walker w(3604);  // a slope of 30 degrees, up and down
        plane(w.h, 30, 4);  // rises towards +x
        auto v = w.step({6, 0, 0});
        CHECK(v.x == 6 && v.y > 1 && w.state() == KILN_FLIGHT_WALK_ON_GROUND);
        v = w.step({-6, 0, 0});
        CHECK(v.x == -6 && v.y <= 0 && w.state() == KILN_FLIGHT_WALK_ON_GROUND);
    }
    {
        // A wide body goes up a slope as high as its front needs, well above the ground under its middle: it is not in
        // the air there, and it stays at that height when it stands.
        Walker w(3605, 2.0f);
        plane(w.h, 30, 4);
        const double rise = 0.5773502691896257;  // the tangent of 30 degrees
        const auto moved = [&](FlightVector order) {
            const auto v = w.step(order);
            auto& at = w.body->position;
            at = {at.x + v.x / 60, at.y + v.y / 60, at.z + v.z / 60};
            CHECK(w.state() == KILN_FLIGHT_WALK_ON_GROUND);
            return v;
        };
        for (int i = 0; i < 20; ++i) moved({6, 0, 0});  // up to that height first
        for (int i = 0; i < 60; ++i) {
            const auto v = moved({6, 0, 0});
            CHECK(v.x == 6 && v.y > 3 && v.y < 4);  // as steep as the ground: tan 30 degrees of 6
        }
        const double over = w.body->position.y - w.body->position.x * rise;
        CHECK(over > 0.7 && over < 0.9);
        for (int i = 0; i < 10; ++i) CHECK(std::abs(moved({}).y) < 0.01f);
        // Somewhere else it stands on what is there.
        w.body->position = {40, 40 * rise + 0.8, 0};
        CHECK(w.step({}).y < -1);
    }
    {
        Walker w(3606, 2.0f);  // on level ground the same height is a way down
        w.body->position = {0, 1.2f, 0};
        const auto v = w.step({6, 0, 0});
        CHECK(v.x == 6 && v.y < -1 && w.state() == KILN_FLIGHT_WALK_COMING_DOWN);
    }
}

void test_ground_order_stops() {
    const auto stopped = [](Walker& w, uint32_t why) {
        const auto v = w.step({6, 0, 0});
        CHECK(v.x == 0 && v.z == 0 && std::abs(v.y) < 0.01f);
        CHECK(w.state() == why);
    };
    {
        Walker w(3610);  // a ledge
        w.h.floor_at = [](double x, double, double* y) { return *y = x > 0.4 ? -3 : 0, true; };
        stopped(w, KILN_FLIGHT_WALK_LEDGE);
        const auto v = w.step({-6, 0, 0});  // away from it
        CHECK(v.x == -6 && w.state() == KILN_FLIGHT_WALK_ON_GROUND);
    }
    {
        Walker w(3611);  // a wall: the ray starts inside it
        w.h.floor_at = [](double x, double, double* y) { return *y = x > 0.4 ? 3 : 0, true; };
        stopped(w, KILN_FLIGHT_WALK_STEEP);
    }
    {
        Walker w(3612);  // 60 degrees up
        plane(w.h, 60, 4);
        stopped(w, KILN_FLIGHT_WALK_STEEP);
        plane(w.h, 60, 0);  // and down
        stopped(w, KILN_FLIGHT_WALK_LEDGE);
    }
    {
        Walker w(3613, 4.0f);  // a wide body stops with its front at the edge, not its middle
        CHECK(w.step({6, 0, 0}).x == 6);
        w.h.floor_at = [](double x, double, double* y) { return *y = x > 1.8 ? -3 : 0, true; };
        stopped(w, KILN_FLIGHT_WALK_LEDGE);
    }
    {
        Walker w(3614);  // deep water ahead
        w.h.wet_at = [](double x, double y, double) { return x > 0.4 && y < 2; };
        stopped(w, KILN_FLIGHT_WALK_WATER);
        w.h.wet_at = [](double x, double y, double) { return x > 0.4 && y < 0.3; };  // a ford
        auto v = w.step({6, 0, 0});
        CHECK(v.x == 6 && w.state() == KILN_FLIGHT_WALK_ON_GROUND);
        w.h.wet_at = [](double, double y, double) { return y < 2; };  // already in it: it may walk out
        v = w.step({6, 0, 0});
        CHECK(v.x == 6 && w.state() == KILN_FLIGHT_WALK_ON_GROUND);
    }
    {
        Walker w(3617);  // high over deep water: it goes on at its height, and doesn't sink to the ground below the water
        w.body->position = {0, 12, 0};
        w.h.wet_at = [](double, double y, double) { return y < 4; };
        auto v = w.step({6, 0, 0});
        CHECK(v.x == 6 && v.y == 0 && w.state() == KILN_FLIGHT_WALK_COMING_DOWN);
        v = w.step({});
        CHECK(v.x == 0 && v.y == 0 && w.state() == KILN_FLIGHT_WALK_COMING_DOWN);
        w.h.wet_at = [](double, double y, double) { return y < 0.3; };  // a ford: it comes down in it
        v = w.step({6, 0, 0});
        CHECK(v.x == 6 && v.y < -1 && w.state() == KILN_FLIGHT_WALK_COMING_DOWN);
        w.body->position = {0, 3, 0};  // under the water already: down to the ground, where it may walk out
        w.h.wet_at = [](double, double y, double) { return y < 4; };
        v = w.step({6, 0, 0});
        CHECK(v.x == 6 && v.y < -1 && w.state() == KILN_FLIGHT_WALK_COMING_DOWN);
    }
    {
        Walker w(3615);  // nothing can be read: it stands
        w.h.ray_reason = "NotLoaded";
        stopped(w, KILN_FLIGHT_WALK_UNKNOWN);
    }
    {
        Walker w(3616);  // nothing below at all
        w.body->position = {0, 20, 0};
        w.h.voxel_hit = false;
        stopped(w, KILN_FLIGHT_WALK_UNKNOWN);
    }
}

void test_ground_order_to_a_place_and_with_an_attitude() {
    {
        Walker w(3620);
        const auto to = [&](const KilnVec3& place) {
            KilnFlightVelocity q{};
            q.size = sizeof q;
            q.flags = KILN_FLIGHT_VELOCITY_ON_GROUND | KILN_FLIGHT_VELOCITY_PLACE;
            q.authority = w.a;
            q.place = place;
            q.max_mps = 6;
            uint32_t res = 99;
            CHECK(flight_submit_velocity(kOwner, &q, &res) == KILN_OK && res == KILN_FLIGHT_ACCEPTED);
            w.h.tick();
            return w.h.invoke_store(true, w.id).velocity;
        };
        auto v = to({3, 70, 0});  // the place's height counts for nothing
        CHECK(std::abs(v.x - 6) < 0.01f && v.y == 0 && v.z == 0 && w.state() == KILN_FLIGHT_WALK_ON_GROUND);
        w.body->position = {3, 0.1f, 0};
        v = to({3, 70, 0});
        CHECK(std::abs(v.x) < 0.01f && std::abs(v.y) < 0.01f && std::abs(v.z) < 0.01f);
    }
    {
        Walker w(3621);
        CHECK(w.h.walk(w.a, {6, 0, 0}, KILN_FLIGHT_VELOCITY_ATTITUDE) == KILN_FLIGHT_ACCEPTED);
        w.h.tick();
        CHECK(w.h.invoke_store(true, w.id).velocity.x == 6 && w.state() == KILN_FLIGHT_WALK_ON_GROUND);
        // Not refreshed: the mode brakes it as after any order.
        w.h.tick();  // the order of the step before still counts once
        w.h.tick(1, 6);
        CHECK(w.state() == KILN_FLIGHT_WALK_NONE);
        KilnFlightVelocity q{};
        q.size = sizeof q;
        q.authority = w.a;
        q.flags = 1u << 4;  // a flag no build has
        uint32_t res = 99;
        CHECK(flight_submit_velocity(kOwner, &q, &res) == KILN_ERR_INVALID_ARGUMENT);
    }
}

void test_readings() {
    Harness h;
    CHECK(h.register_flight());
    auto& body = h.add_entity(3020);
    body.actor_flags = kReadyBit | kGroundedBit;
    body.position = {0, 0, 0};
    const auto a = h.authority_of(h.grant_lease(3020));

    // A lease without a flight: on the ground, not started, and it could take off.
    auto r = h.read(a);
    CHECK(r.phase == KILN_FLIGHT_GROUNDED && r.result == KILN_FLIGHT_NOT_STARTED && r.take_off == KILN_FLIGHT_ACCEPTED);
    CHECK(r.step == h.step && r.landing.refusal == KILN_LANDING_NOT_FLYING && r.landing_broken == KILN_LANDING_PENDING);
    CHECK(!(r.flags & KILN_FLIGHT_READING_PROFILE));
    CHECK(!flight_owns_body(3020));

    // Foreign: nothing was read, and nothing says yes.
    r = h.read(a, kOther);
    CHECK(r.result == KILN_FLIGHT_NO_AUTHORITY && r.take_off == KILN_FLIGHT_NO_AUTHORITY && r.step == 0);
    CHECK(r.phase == KILN_FLIGHT_LOST_AUTHORITY && r.landing.refusal == KILN_LANDING_NO_AUTHORITY);
    // An error return leaves no ACCEPTED (0) behind either.
    KilnFlightReading small{};
    small.size = offsetof(KilnFlightReading, body) - 8;  // shorter than any caller's
    CHECK(flight_read(kOwner, &a, &small) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(small.result == KILN_FLIGHT_NOT_READY && small.take_off == KILN_FLIGHT_NOT_READY);
    KilnFlightReading unread{};
    unread.size = sizeof unread;
    CHECK(flight_read(kOwner, nullptr, &unread) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(unread.result == KILN_FLIGHT_NOT_READY && unread.take_off == KILN_FLIGHT_NOT_READY);
    CHECK(flight_read(kOwner, &a, nullptr) == KILN_ERR_INVALID_ARGUMENT);
    KilnLandingCheck zeroed{};
    CHECK(zeroed.refusal == KILN_LANDING_PENDING);

    // In the air, under Kiln's flight.
    const auto profile = h.momentum_profile(6, 4, 20, 14, 2, 90);
    CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_ACCEPTED);
    CHECK(h.read(a).phase == KILN_FLIGHT_TAKING_OFF);
    h.tick();
    body.actor_flags = kReadyBit | kFlyingBit;
    body.position = {0, 12, 0};
    h.tick();
    CHECK(h.fly(a, {5, 1, 0}) == KILN_FLIGHT_ACCEPTED);
    const uint64_t ordered = h.step;
    body.velocity = {4, 1, 0};
    h.tick();
    r = h.read(a);
    CHECK(r.phase == KILN_FLIGHT_AIRBORNE && r.result == KILN_FLIGHT_ACCEPTED && r.step == h.step);
    CHECK(r.velocity[0] == 4 && r.velocity[1] == 1 && r.commanded[0] == 5 && r.commanded[1] == 1);
    CHECK(r.command_step == ordered && (r.flags & KILN_FLIGHT_READING_VELOCITY_ORDER));
    CHECK(r.ground == KILN_FLIGHT_GROUND_FOUND && std::abs(r.height - 12) < 0.01f);
    CHECK((r.flags & KILN_FLIGHT_READING_PROFILE) && r.mode == KILN_FLIGHT_MOMENTUM);
    CHECK(r.profile.horizontal_mps == 6 && r.profile.ceiling_metres == 14 && r.profile.deceleration_mps2 == 2 &&
          r.profile.turn_degrees_per_second == 90);
    CHECK(r.take_off != KILN_FLIGHT_ACCEPTED);

    // Far above the ground: a long ray every sixth step, and past 250 m there is nothing.
    body.position = {0, 100, 0};
    h.tick();
    r = h.read(a);
    CHECK(r.ground == KILN_FLIGHT_GROUND_FOUND && std::abs(r.height - 100) < 0.01f);
    body.position = {0, 400, 0};
    h.tick(6);
    r = h.read(a);
    CHECK(r.ground == KILN_FLIGHT_GROUND_NONE && r.height == -1);

    // A body the engine counts as flying, without a take-off of Kiln's: the reading says what the engine says.
    auto& wild = h.add_entity(3021);
    wild.position = {0, 0.3, 0};
    const auto w = h.authority_of(h.grant_lease(3021));
    r = h.read(w);
    CHECK(r.phase == KILN_FLIGHT_AIRBORNE && r.result == KILN_FLIGHT_NOT_STARTED && r.take_off == KILN_FLIGHT_ACCEPTED);
    CHECK(h.inspect(w).result == KILN_FLIGHT_NOT_STARTED);  // inspect_flight keeps its answers
    CHECK(h.drive(w, {1, 0, 0}) == KILN_FLIGHT_NOT_STARTED && h.fly(w, {1, 0, 0}) == KILN_FLIGHT_NOT_STARTED);
    CHECK(!flight_owns_body(3021));  // reading takes nothing over
    h.tick();
    CHECK(h.invoke_store(false, 3021).velocity.x == 99);
    // take_off on it is a yes: taken over in place, no start event.
    h.emitted.clear();
    const auto taken = h.take_off(w, KILN_TAKE_OFF_LIFT, &profile);
    CHECK(taken.result == KILN_FLIGHT_ACCEPTED && taken.phase == KILN_FLIGHT_AIRBORNE);
    h.tick();
    CHECK(h.emitted.empty() && flight_owns_body(3021));

    // Flight off: unavailable, never yes.
    g_ledger_ready = false;
    h.tick();
    r = h.read(a);
    CHECK(r.result == KILN_FLIGHT_UNAVAILABLE && r.take_off == KILN_FLIGHT_UNAVAILABLE);
    CHECK(r.landing.refusal == KILN_LANDING_UNAVAILABLE);
}

void test_take_off_entry() {
    Harness h;
    CHECK(h.register_flight());
    auto& body = h.add_entity(3030);
    body.actor_flags = kReadyBit | kGroundedBit;
    body.position = {0, 0, 0};
    const auto a = h.authority_of(h.grant_lease(3030));
    KilnFlightTakeOff t{};
    t.size = sizeof t;
    t.profile.size = sizeof t.profile;
    KilnFlightState s{}; s.size = sizeof s;
    t.profile.mode = KILN_FLIGHT_MOMENTUM_DEFAULTS;
    CHECK(flight_take_off(kOwner, &a, &t, &s) == KILN_ERR_INVALID_ARGUMENT);
    t.profile.mode = KILN_FLIGHT_HOVER, t.style = 2;
    CHECK(flight_take_off(kOwner, &a, &t, &s) == KILN_ERR_INVALID_ARGUMENT);
    t.style = 0, t.flags = 2;
    CHECK(flight_take_off(kOwner, &a, &t, &s) == KILN_ERR_INVALID_ARGUMENT);
    t.flags = 1;  // a profile of zeros
    CHECK(flight_take_off(kOwner, &a, &t, &s) == KILN_ERR_INVALID_ARGUMENT);
    // Momentum with a profile takes the declared coasting when both are zero.
    auto coast = h.momentum_profile(6, 4, 20, 14, 0, 0);
    CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &coast).result == KILN_FLIGHT_ACCEPTED);
    auto r = h.read(a);
    CHECK(r.mode == KILN_FLIGHT_MOMENTUM && r.profile.deceleration_mps2 == 2 && r.profile.turn_degrees_per_second == 90);
}

// A pet far from everybody: its base lease waits for the body, and so does a take-off.
void test_take_off_while_the_lease_waits() {
    Harness h;
    CHECK(h.register_flight());
    const auto profile = h.hover_profile(6, 4, 20, 24);
    const auto pending = [&](KilnEntity entity, uint32_t role) {
        auto& body = h.add_entity(entity);
        body.actor_flags = kGroundedBit;  // asleep: not ready for gameplay
        body.position = {0, 0, 0};
        KilnControlRequest q{};
        q.size = sizeof q, q.role = role, q.flags = kWaitForReady;
        KilnControlState s{};
        s.size = sizeof s;
        CHECK(h.broker.bind(kOwner, entity, KILN_CONTROL_BASELINE_ENEMY, 1, &q.body) == KILN_OK);
        CHECK(h.broker.next_request(kOwner, &q.request_id) == KILN_OK);
        CHECK(h.broker.acquire(kOwner, &q, &s) == KILN_OK && s.lease);
        return s;
    };
    const auto state = [&](KilnHandle lease) {
        KilnControlState s{};
        s.size = sizeof s;
        CHECK(h.broker.query(lease, &s) == KILN_OK);
        return s;
    };
    const auto follow = pending(3040, KILN_CONTROL_ROLE_PET_FOLLOW), stay = pending(3041, KILN_CONTROL_ROLE_PET_STAY);
    h.tick(60 * 20);  // far longer than the 5 s a body has otherwise
    auto s = state(follow.lease);
    CHECK(s.lease_state == KILN_CONTROL_PENDING);
    auto a = h.authority_of(s);
    CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_NOT_READY);
    CHECK(h.take_off(a, KILN_TAKE_OFF_RUNNING, &profile).result == KILN_FLIGHT_NOT_READY);
    KilnFlightState old{};
    old.size = sizeof old;
    CHECK(flight_start(kOwner, &a, &profile, &old) == KILN_OK && old.result == KILN_FLIGHT_NO_AUTHORITY);  // as in 33.x
    CHECK(h.drive(a, {1, 0, 0}) == KILN_FLIGHT_NO_AUTHORITY && h.inspect(a).result == KILN_FLIGHT_NO_AUTHORITY);
    // every call of 0.2.0-dev.33.28 says the same as the take-off: not ready, nothing read
    CHECK(h.fly(a, {1, 0, 0}) == KILN_FLIGHT_NOT_READY);
    const auto r = h.read(a);
    CHECK(r.phase == KILN_FLIGHT_GROUNDED && r.result == KILN_FLIGHT_NOT_READY && r.take_off == KILN_FLIGHT_NOT_READY);
    CHECK(r.step == 0 && r.height == -1 && r.landing.refusal == KILN_LANDING_PENDING && r.landing.step == 0);
    CHECK(h.check(a).refusal == KILN_LANDING_PENDING && h.land(a).refusal == KILN_LANDING_PENDING);
    CHECK(h.cancel(a).result == KILN_FLIGHT_NOT_READY && h.cancel(a).phase == KILN_FLIGHT_GROUNDED);
    // no wait that ends in a flight: a role that can't fly, another owner, another body
    CHECK(h.take_off(h.authority_of(state(stay.lease)), KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_NO_AUTHORITY);
    KilnFlightTakeOff t{};
    t.size = sizeof t, t.flags = KILN_TAKE_OFF_PROFILE, t.profile = profile;
    CHECK(flight_take_off(kOther, &a, &t, &old) == KILN_OK && old.result == KILN_FLIGHT_NO_AUTHORITY);
    CHECK(h.fly(a, {1, 0, 0}, {1, 0, 0}, kOther) == KILN_FLIGHT_NO_AUTHORITY && h.read(a, kOther).result == KILN_FLIGHT_NO_AUTHORITY);
    CHECK(h.landing_call(a, true, -1, nullptr, kOther).refusal == KILN_LANDING_NO_AUTHORITY);
    auto wrong = a;
    wrong.body.entity = 3041;
    CHECK(h.take_off(wrong, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_NO_AUTHORITY);
    // somebody comes: the same lease is granted, and takes off
    h.entities.at(3040).actor_flags = kReadyBit | kGroundedBit;
    h.tick(5);
    s = state(follow.lease);
    CHECK(s.lease_state == KILN_CONTROL_ACTIVE);
    CHECK(h.take_off(h.authority_of(s), KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_ACCEPTED);
    // ended: a plain no
    CHECK(h.broker.release(kOwner, follow.lease) == KILN_OK);
    h.tick(10);
    CHECK(h.take_off(h.authority_of(s), KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_NO_AUTHORITY);
    CHECK(h.read(h.authority_of(s)).result == KILN_FLIGHT_NO_AUTHORITY && h.cancel(h.authority_of(s)).result == KILN_FLIGHT_NO_AUTHORITY);
}

void test_falling_retake_and_modes() {
    {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3040);
        body.position = {0, 20, 0};
        const auto a = armed(h, 3040);
        CHECK(h.read(a).phase == KILN_FLIGHT_AIRBORNE);  // one call of 33.28: the new rules count
        body.actor_flags = kReadyBit;  // knocked out of the air
        h.tick();
        CHECK(h.read(a).phase == KILN_FLIGHT_FALLING && h.read(a).result == KILN_FLIGHT_NOT_READY);
        CHECK(h.inspect(a).phase == KILN_FLIGHT_LOST_AUTHORITY && !flight_owns_body(3040));
        CHECK(h.fly(a, {1, 0, 0}) == KILN_FLIGHT_NOT_READY);
        h.tick(10);
        CHECK(h.read(a).phase == KILN_FLIGHT_FALLING);
        body.actor_flags = kReadyBit | kFlyingBit;  // it flies again by itself
        h.tick();
        CHECK(h.read(a).phase == KILN_FLIGHT_AIRBORNE && h.inspect(a).phase == KILN_FLIGHT_AIRBORNE);
        CHECK(h.fly(a, {1, 0, 0}) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        CHECK(h.invoke_store(true, 3040).velocity.x == 1);
        body.actor_flags = kReadyBit;
        h.tick();
        body.actor_flags = kReadyBit | kGroundedBit;
        body.position = {0, 0, 0};
        h.tick();
        CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED && h.inspect(a).phase == KILN_FLIGHT_GROUNDED);
        // From the ground the next take-off may choose another mode and other limits.
        const auto momentum = h.momentum_profile(9, 4, 20, 30);
        CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &momentum).result == KILN_FLIGHT_ACCEPTED);
        const auto r = h.read(a);
        CHECK(r.mode == KILN_FLIGHT_MOMENTUM && r.profile.horizontal_mps == 9 && r.profile.ceiling_metres == 30);
        // In the air (and on the way there) the other mode is still NotReady.
        const auto hover = h.hover_profile();
        CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &hover).result == KILN_FLIGHT_NOT_READY);
        CHECK(h.read(a).mode == KILN_FLIGHT_MOMENTUM);
    }
    {
        // A take-off that timed out can be tried again.
        Harness h;
        CHECK(h.register_flight());
        auto& stuck = h.add_entity(3041);
        stuck.actor_flags = kReadyBit | kGroundedBit;
        stuck.collider_enabled = false;
        const auto a = h.authority_of(h.grant_lease(3041));
        const auto profile = h.hover_profile();
        CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_ACCEPTED);
        h.tick(55, 12);
        CHECK(h.inspect(a).phase == KILN_FLIGHT_TIMED_OUT);
        auto r = h.read(a);
        CHECK(r.phase == KILN_FLIGHT_GROUNDED && r.result == KILN_FLIGHT_NOT_READY);  // it stands
        stuck.collider_enabled = true;
        const auto again = h.take_off(a, KILN_TAKE_OFF_LIFT, &profile);
        CHECK(again.result == KILN_FLIGHT_ACCEPTED && again.phase == KILN_FLIGHT_TAKING_OFF);
        h.tick();
        CHECK(h.emitted.size() == 1);
    }
}

void test_in_air_notes() {
    Harness h;
    CHECK(h.register_flight());
    auto& body = h.add_entity(3050, 7);
    body.actor_flags = kReadyBit | kGroundedBit;
    body.position = {0, 0, 0};
    const auto a = h.authority_of(h.grant_lease(3050));
    const auto profile = h.hover_profile();
    CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_ACCEPTED);
    h.tick(3);
    CHECK(h.air.empty());
    body.actor_flags = kReadyBit;  // a jump on the ground is not flight
    h.tick();
    CHECK(h.air.empty());
    body.actor_flags = kReadyBit | kFlyingBit;
    h.tick(5);
    CHECK(h.air.size() == 1 && h.air[0].body == 3050 && h.air[0].incarnation == 7 && h.air[0].in_air == 1);
    body.actor_flags = kReadyBit;  // falling is still in the air
    h.tick(5);
    CHECK(h.air.size() == 1);
    body.actor_flags = kReadyBit | kGroundedBit;
    h.tick(5);
    CHECK(h.air.size() == 2 && h.air[1].in_air == 0);

    // The lease is lost in the air: it stays as told until the body is seen on the ground.
    h.air.clear();
    CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_ACCEPTED);
    body.actor_flags = kReadyBit | kFlyingBit;
    h.tick(3);
    CHECK(h.air.size() == 1 && h.air[0].in_air == 1);
    CHECK(h.broker.release(kOwner, a.lease) == KILN_OK);
    h.tick(3);
    CHECK(h.air.size() == 1);
    body.actor_flags = kReadyBit | kGroundedBit;
    h.tick(3);
    CHECK(h.air.size() == 2 && h.air[1].in_air == 0 && h.air[1].body == 3050);
    h.tick(3);
    CHECK(h.air.size() == 2);

    // A body that disappears is not told again.
    h.air.clear();
    auto& gone = h.add_entity(3051, 9);
    gone.position = {0, 20, 0};
    const auto g = h.authority_of(h.grant_lease(3051));
    CHECK(h.take_off(g, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_ACCEPTED);
    h.tick();
    CHECK(h.air.size() == 1 && h.air[0].in_air == 1);
    gone.exists = false;
    h.tick(5);
    CHECK(h.air.size() == 1);

    // A body that flies without a take-off of Kiln's counts once a lease reads it.
    h.air.clear();
    auto& wild = h.add_entity(3052, 4);
    const auto w = h.authority_of(h.grant_lease(3052));
    CHECK(h.air.empty());
    h.read(w);
    h.tick(3);
    CHECK(h.air.size() == 1 && h.air[0].body == 3052 && h.air[0].in_air == 1);
    wild.actor_flags = kReadyBit | kGroundedBit;
    h.tick(3);
    CHECK(h.air.size() == 2 && h.air[1].in_air == 0);
}

// The ground drive beside flight's program, on the same fake world.
void with_ground_program(Harness& h) {
    auto& world = h.world_api;
    world.component_hash = [](KilnStr name) -> uint32_t { return Harness::is_str(name, "ActorInput") ? 9 : 1; };
    world.read_other = [](KilnProgramCtx*, uint64_t, KilnEntity e, uint32_t* size) -> const void* {
        return Harness::world_component(e, 1, size);
    };
    std::string why;
    CHECK(ground_program_register(&world, &why));
}

KilnGroundDriveCommand gallop(const KilnControlState& lease) {
    KilnGroundDriveCommand q{};
    q.size = sizeof q;
    q.body = lease.body;
    q.lease = lease.lease;
    q.transition_sequence = lease.transition_sequence;
    q.move_x = 1;
    q.gait = KILN_GROUND_SPRINT;
    return q;
}

void forget_input(FakeEntity& body) { body.input_bytes.fill(0); }

void test_running_take_off() {
    for (const bool ordered : {true, false}) for (const bool momentum : {false, true}) {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3060);
        body.actor_flags = kReadyBit | kGroundedBit;
        body.position = {0, 0, 0};
        const auto lease = h.grant_lease(3060, KILN_CONTROL_ROLE_RIDDEN);
        with_ground_program(h);
        const auto a = h.authority_of(lease);
        auto command = gallop(lease);
        uint32_t result = KILN_GROUND_UNAVAILABLE;
        h.tick();
        CHECK(ground_submit(kOwner, &command, &result) == KILN_OK && result == KILN_GROUND_QUEUED);
        h.tick();
        CHECK(body.read_input_world_move().x == 1);
        body.velocity = {12, 0, 0};
        body.action_active = true;  // neither an action nor the ground is waited for
        body.actor_flags = kReadyBit;  // in the middle of a jump
        CHECK(h.read(a).take_off == KILN_FLIGHT_ACCEPTED);
        body.actor_flags = kReadyBit | kGroundedBit;
        h.emitted.clear();
        const auto profile = momentum ? h.momentum_profile() : h.hover_profile();
        const auto taken = h.take_off(a, KILN_TAKE_OFF_RUNNING, &profile);
        CHECK(taken.result == KILN_FLIGHT_ACCEPTED && taken.phase == KILN_FLIGHT_TAKING_OFF);
        if (ordered) CHECK(h.fly(a, {12, 4, 0}) == KILN_FLIGHT_ACCEPTED);
        CHECK(!flight_owns_body(3060));
        forget_input(body);
        h.tick();
        CHECK(h.emitted.size() == 1 && h.emitted[0].name == "EnterFlyingStateEvent" && h.emitted[0].target == 3060);
        CHECK(body.read_input_world_move().x == 1);  // the newest ground order again: somebody drives in every step
        // The engine reads the event: it flies and runs a velocity store in the same step, either of the two.
        body.actor_flags = kReadyBit | kFlyingBit;
        for (const bool active : {true, false}) {
            const auto wrote = h.invoke_store(active, 3060, {0, 0, 0});
            CHECK(wrote.velocity.x == 12 && wrote.velocity.y == (ordered ? 4 : 0));
        }
        body.velocity = {12, static_cast<float>(ordered ? 4 : 0), 0};
        body.position.y = 0.3;
        h.tick();
        CHECK(flight_owns_body(3060) && h.read(a).phase == KILN_FLIGHT_AIRBORNE);
        CHECK(h.emitted.size() == 1);
        const auto first = h.invoke_store(false, 3060).velocity;
        CHECK(first.x > 11.5f);  // no step at zero and no jump down to the mode's 6 m/s
    }
    // The engine never flies: after ten steps the body is back on the ground, and the ground drive is the caller's.
    Harness h;
    CHECK(h.register_flight());
    auto& body = h.add_entity(3061);
    body.actor_flags = kReadyBit | kGroundedBit;
    body.position = {0, 0, 0};
    const auto lease = h.grant_lease(3061, KILN_CONTROL_ROLE_RIDDEN);
    with_ground_program(h);
    const auto a = h.authority_of(lease);
    auto command = gallop(lease);
    uint32_t result = KILN_GROUND_UNAVAILABLE;
    h.tick();
    CHECK(ground_submit(kOwner, &command, &result) == KILN_OK);
    h.tick();
    const auto profile = h.hover_profile();
    CHECK(h.take_off(a, KILN_TAKE_OFF_RUNNING, &profile).result == KILN_FLIGHT_ACCEPTED);
    for (int i = 0; i < 9; ++i) {
        forget_input(body);
        h.tick();
        CHECK(body.read_input_world_move().x == 1 && h.read(a).phase == KILN_FLIGHT_TAKING_OFF);
    }
    h.tick(3);
    CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED && !flight_owns_body(3061));
    CHECK(body.read_input_world_move().x == 0);  // the held order ended with the attempt
    CHECK(h.emitted.size() == 1);
    CHECK(ground_submit(kOwner, &command, &result) == KILN_OK && result == KILN_GROUND_QUEUED);
    // A pivot is within 16 m of the feet, as a flight's. A caller from before it sends the shorter command.
    for (const float pivot : {16.5f, -16.5f, std::nanf("")}) {
        command.pivot = pivot;
        CHECK(ground_submit(kOwner, &command, &result) == KILN_ERR_INVALID_ARGUMENT);
    }
    command.size = offsetof(KilnGroundDriveCommand, pivot);
    CHECK(ground_submit(kOwner, &command, &result) == KILN_OK && result == KILN_GROUND_QUEUED);
}

// The seat orders the creature to stand in every step in which the mod steers. In the step of the take-off that is no
// reason to brake: the body keeps the order it ran under. Another run is an order like any other.
void test_running_take_off_keeps_its_run() {
    for (const float move : {0.0f, -1.0f}) {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3063);
        body.actor_flags = kReadyBit | kGroundedBit;
        body.position = {0, 0, 0};
        body.velocity = {12, 0, 0};
        const auto lease = h.grant_lease(3063, KILN_CONTROL_ROLE_RIDDEN);
        with_ground_program(h);
        const auto a = h.authority_of(lease);
        auto command = gallop(lease);
        uint32_t result = KILN_GROUND_UNAVAILABLE;
        h.tick();
        CHECK(ground_submit(kOwner, &command, &result) == KILN_OK && result == KILN_GROUND_QUEUED);
        h.tick();
        command.move_x = move;
        CHECK(ground_submit(kOwner, &command, &result) == KILN_OK && result == KILN_GROUND_QUEUED);
        const auto profile = h.hover_profile();
        CHECK(h.take_off(a, KILN_TAKE_OFF_RUNNING, &profile).result == KILN_FLIGHT_ACCEPTED);
        for (int i = 0; i < 3; ++i) {
            forget_input(body);
            h.tick();
            CHECK(body.read_input_world_move().x == (move == 0 ? 1 : -1));
        }
    }
    // Without a take-off to stand is to stand.
    Harness h;
    auto& body = h.add_entity(3064);
    body.actor_flags = kReadyBit | kGroundedBit;
    const auto lease = h.grant_lease(3064, KILN_CONTROL_ROLE_RIDDEN);
    with_ground_program(h);
    auto command = gallop(lease);
    uint32_t result = KILN_GROUND_UNAVAILABLE;
    for (const float move : {1.0f, 0.0f}) {
        ground_program_update(h.epoch, h.broker_program_id, h.step + 1);
        command.move_x = move;
        CHECK(ground_submit(kOwner, &command, &result) == KILN_OK && result == KILN_GROUND_QUEUED);
        h.tick();
        CHECK(body.read_input_world_move().x == move);
    }
}

// The press that makes a rider's creature take off at a run also reaches the seat, which orders a jump in the same step.
void test_running_take_off_is_no_jump() {
    static KilnWorldApi jumps{};
    static KilnWrapStageFn around = nullptr;
    static KilnEntity id = 3065;
    static int jumped = 0;
    for (const bool takes_off : {false, true}) {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(id);
        body.actor_flags = kReadyBit | kGroundedBit;
        body.position = {0, 0, 0};
        const auto lease = h.grant_lease(id, KILN_CONTROL_ROLE_RIDDEN);
        with_ground_program(h);
        jumps = h.world_api;
        jumps.component_hash = [](KilnStr name) -> uint32_t {
            return Harness::is_str(name, "MovementColliderConfig") ? Harness::world_hash(name) : 1;
        };
        jumps.game_program_find = [](uint32_t, KilnStr) { return 3; };
        jumps.game_program_list = [](uint32_t, int32_t, int32_t, KilnStr* names, uint32_t) {
            names[0] = {"Actor", 5};
            names[1] = {"ActorInput", 10};
            return 2;
        };
        jumps.game_program_contract = [](uint32_t, int32_t, uint32_t* hash, char*, uint32_t, uint32_t*) -> KilnResult {
            *hash = 0x334e9f22;
            return KILN_OK;
        };
        jumps.game_program_wrap = [](KilnOwner, uint32_t, int32_t, int32_t, int32_t, KilnWrapStageFn fn, void*,
                                     KilnHandle* out) -> KilnResult {
            around = fn;
            *out = 7;
            return KILN_OK;
        };
        jumps.game_program_unwrap = [](KilnHandle) -> KilnResult { return KILN_OK; };
        jumps.game_wrap_info = [](KilnHandle, KilnGameWrapInfo* out) -> KilnResult {
            out->state = KILN_WRAP_ACTIVE;
            return KILN_OK;
        };
        jumps.game_slice_iterate = [](KilnGameSlice*, KilnSliceEntityFn each, void* user) -> KilnResult {
            uint64_t iter = id;
            each(&iter, 0, id, user);
            return KILN_OK;
        };
        jumps.game_slice_slot = [](KilnGameSlice*, const uint64_t*, int32_t, int32_t slot, uint32_t* size,
                                   uint8_t* writable) -> void* {
            auto& e = g_h->entities.at(id);
            if (writable) *writable = 1;
            *size = static_cast<uint32_t>(slot ? e.input_bytes.size() : e.actor_bytes.size());
            e.sync_buffers();
            return slot ? e.input_bytes.data() : e.actor_bytes.data();
        };
        jumps.game_slice_mark = [](KilnGameSlice*, const uint64_t*, int32_t, int32_t) -> KilnResult { return KILN_OK; };
        jumps.game_slice_run_original = [](KilnGameSlice*) -> KilnResult {  // the engine's own jump program
            jumped += g_h->entities.at(id).input_bytes[GroundJumpLayout{}.type] == GroundJumpLayout{}.ordinary;
            return KILN_OK;
        };
        CHECK(ground_jump_init(&jumps));
        const auto step = [&] {
            KilnTickInfo tick{};
            tick.step = h.step + 1;
            tick.clock = 100 + h.step;
            tick.clock_period = 1;
            ground_jump_pre(h.epoch, &tick);
            h.tick();
            uint32_t ids[] = {static_cast<uint32_t>(id)};
            KilnGameSlice slice{};
            slice.world_kind = KILN_WORLD_SERVER;
            slice.count = 1;
            slice.entity_ids = ids;
            slice.entity_stride = 16;
            slice.step = h.step;
            around(&slice, nullptr);
        };
        jumped = 0;
        step();
        auto command = gallop(lease);
        command.jump = 1;
        uint32_t result = KILN_GROUND_UNAVAILABLE;
        CHECK(ground_submit(kOwner, &command, &result) == KILN_OK && result == KILN_GROUND_QUEUED);
        const auto profile = h.hover_profile();
        if (takes_off)
            CHECK(h.take_off(h.authority_of(lease), KILN_TAKE_OFF_RUNNING, &profile).result == KILN_FLIGHT_ACCEPTED);
        for (int i = 0; i < 3; ++i) step();
        CHECK(jumped == (takes_off ? 0 : 1));
        ground_jump_pre(0, nullptr);
    }
}

// A command with a pivot is refused as a whole where the stages aren't there; otherwise its pivot goes with the input it wrote.
void test_ground_pivot_command() {
    static KilnWorldApi turns{};
    static KilnWrapStageFn stages[3]{};
    static void* users[3]{};
    static int wraps = 0;
    static std::array<uint8_t, 56> transform{};
    constexpr KilnEntity id = 3066;
    wraps = 0;
    Harness h;
    auto& body = h.add_entity(id);
    body.actor_flags = kReadyBit | kGroundedBit;
    const auto lease = h.grant_lease(id, KILN_CONTROL_ROLE_RIDDEN);
    with_ground_program(h);
    ground_program_update(h.epoch, h.broker_program_id, h.step + 1);
    auto command = gallop(lease);
    uint32_t result = KILN_GROUND_UNAVAILABLE;
    command.pivot = -0.8f;
    forget_input(body);
    CHECK(ground_submit(kOwner, &command, &result) == KILN_OK && result == KILN_GROUND_PIVOT_UNAVAILABLE);
    h.tick();
    CHECK(body.read_input_world_move().x == 0);  // nothing of it

    turns = h.world_api;
    turns.game_program_find = [](uint32_t, KilnStr name) { return Harness::is_str(name, "actor_rotation") ? 5 : 9; };
    turns.game_program_list = [](uint32_t, int32_t index, int32_t list, KilnStr* names, uint32_t) {
        const bool places = index == 5 || list == KILN_GAME_LIST_READ;
        names[0] = places ? KilnStr{"CurrentTransform", 16} : KilnStr{"MovementVector", 14};
        names[1] = places ? KilnStr{"LastTransform", 13} : KilnStr{"NetworkMovementVelocity", 23};
        return 2;
    };
    turns.game_program_wrap = [](KilnOwner, uint32_t, int32_t, int32_t, int32_t, KilnWrapStageFn fn, void* user, KilnHandle* out) -> KilnResult {
        stages[wraps] = fn, users[wraps] = user;
        *out = 40 + ++wraps;
        return KILN_OK;
    };
    turns.game_program_unwrap = [](KilnHandle) -> KilnResult { return KILN_OK; };
    turns.game_wrap_info = [](KilnHandle, KilnGameWrapInfo* out) -> KilnResult {
        out->state = KILN_WRAP_ACTIVE;
        return KILN_OK;
    };
    turns.game_slice_iterate = [](KilnGameSlice*, KilnSliceEntityFn each, void* user) -> KilnResult {
        uint64_t iter = id;
        each(&iter, 0, id, user);
        return KILN_OK;
    };
    turns.game_slice_slot = [](KilnGameSlice*, const uint64_t*, int32_t, int32_t, uint32_t* size, uint8_t* writable) -> void* {
        *size = 56, *writable = 1;
        return transform.data();
    };
    turns.game_slice_mark = [](KilnGameSlice*, const uint64_t*, int32_t, int32_t) -> KilnResult { return KILN_OK; };
    KilnTickInfo tick{};
    tick.clock_delta = 2;
    ground_pivot_init(&turns, true);
    ground_pivot_pre(h.epoch, &tick);
    // A quarter turn in the step after the command; by how much the body moved, in metres.
    const auto moved = [&] {
        const auto set = [](float y, float w) {
            const float q[] = {0, y, 0, w};
            transform.fill(0);
            std::memcpy(transform.data() + 24, q, sizeof q);
        };
        ground_program_update(h.epoch, h.broker_program_id, h.step + 1);
        CHECK(ground_submit(kOwner, &command, &result) == KILN_OK && result == KILN_GROUND_QUEUED);
        h.tick();
        CHECK(body.read_input_world_move().x == 1);
        tick.step = h.step + 1;
        ground_pivot_pre(h.epoch, &tick);
        uint32_t ids[] = {static_cast<uint32_t>(id), 0, 0, 0};
        KilnGameSlice slice{};
        slice.world_kind = KILN_WORLD_SERVER;
        slice.count = 1;
        slice.entity_ids = ids;
        slice.entity_stride = 16;
        slice.step = tick.step;
        set(0, 1);
        if (wraps) stages[0](&slice, users[0]);
        const float half = std::sqrt(0.5f);
        set(half, half);
        if (wraps) stages[1](&slice, users[1]);
        int64_t at[3];
        std::memcpy(at, transform.data(), sizeof at);
        return std::array<double, 2>{static_cast<double>(at[0]) / 4294967296.0, static_cast<double>(at[2]) / 4294967296.0};
    };
    command.pivot = 0;
    CHECK((moved() == std::array<double, 2>{0, 0}) && wraps == 0);  // nobody asks: nothing of the game is wrapped
    command.pivot = -0.8f;
    const auto by = moved();
    CHECK(wraps == 3 && std::abs(by[0] - 0.8) < 1e-5 && std::abs(by[1] + 0.8) < 1e-5);
    command.size = offsetof(KilnGroundDriveCommand, pivot);  // a mod built before there was a pivot
    CHECK((moved() == std::array<double, 2>{0, 0}));
    command.size = sizeof command;
    for (const float wrong : {std::nanf(""), INFINITY, -100.5f}) {
        command.pivot = wrong;
        CHECK(ground_submit(kOwner, &command, &result) == KILN_ERR_INVALID_ARGUMENT);
    }
    command.pivot = 1, command.reserved2 = 1;
    CHECK(ground_submit(kOwner, &command, &result) == KILN_ERR_INVALID_ARGUMENT);
    command.reserved2 = 0, --command.size;
    CHECK(ground_submit(kOwner, &command, &result) == KILN_OK && result == KILN_GROUND_QUEUED);
    command.size = offsetof(KilnGroundDriveCommand, pivot) - 1;
    CHECK(ground_submit(kOwner, &command, &result) == KILN_ERR_INVALID_ARGUMENT);
    ground_pivot_reset_for_test();
    ground_program_update(0, 0, 0);
}

void test_running_needs_its_event() {
    Harness h;
    CHECK(h.register_flight(true, true, false));
    auto& body = h.add_entity(3062);
    body.actor_flags = kReadyBit | kGroundedBit;
    body.position = {0, 0, 0};
    const auto a = h.authority_of(h.grant_lease(3062));
    const auto profile = h.hover_profile();
    h.tick();
    CHECK(h.take_off(a, KILN_TAKE_OFF_RUNNING, &profile).result == KILN_FLIGHT_UNAVAILABLE);
    CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_ACCEPTED);
}

void test_ground_cleanup_and_resubmission() {
    Harness h;
    auto& body = h.add_entity(2060);
    body.actor_flags = kReadyBit | kGroundedBit;
    const auto lease = h.grant_lease(2060);
    auto& world = h.world_api;
    world.component_hash = [](KilnStr name) -> uint32_t { return Harness::is_str(name, "ActorInput") ? 9 : 1; };
    world.read_other = [](KilnProgramCtx*, uint64_t, KilnEntity e, uint32_t* size) -> const void* {
        return Harness::world_component(e, 1, size);
    };
    std::string why;
    CHECK(ground_program_register(&world, &why));
    ground_program_update(h.epoch, h.broker_program_id, h.step + 1);
    KilnGroundDriveCommand command{};
    command.size = sizeof command;
    command.body = lease.body;
    command.lease = lease.lease;
    command.transition_sequence = lease.transition_sequence;
    command.move_x = 1;
    uint32_t result = KILN_GROUND_UNAVAILABLE;
    body.input_size = 0;
    CHECK(ground_submit(kOwner, &command, &result) == KILN_OK && result == KILN_GROUND_UNSUPPORTED_BODY);
    body.input_size = g_layout.input_size;
    CHECK(ground_submit(kOwner, &command, &result) == KILN_OK && result == KILN_GROUND_QUEUED);
    h.tick();
    CHECK(body.read_input_world_move().x == 1);
    // The Pre still sees a live body, but the worker gets no lifetime answer for the stop.
    h.lifetime_busy = true;
    ground_program_update(h.epoch, h.broker_program_id, h.step + 1);
    h.tick();
    CHECK(body.read_input_world_move().x == 1);
    h.lifetime_busy = false;
    ground_program_update(h.epoch, h.broker_program_id, h.step + 1);
    h.tick();
    CHECK(body.read_input_world_move().x == 0);

    // Submit between the worker draining its queue and completing the stop.
    ground_program_update(h.epoch, h.broker_program_id, h.step + 1);
    CHECK(ground_submit(kOwner, &command, &result) == KILN_OK && result == KILN_GROUND_QUEUED);
    h.tick();
    CHECK(body.read_input_world_move().x == 1);
    static KilnGroundDriveCommand pending{};
    pending = command;
    pending.move_x = -1;
    world.write_other = [](KilnProgramCtx* ctx, uint64_t slot, KilnEntity e, uint32_t* size) -> void* {
        g_h->world_api.write_other = &Harness::world_write_other;
        uint32_t queued = KILN_GROUND_UNAVAILABLE;
        CHECK(ground_submit(kOwner, &pending, &queued) == KILN_OK && queued == KILN_GROUND_QUEUED);
        return Harness::world_write_other(ctx, slot, e, size);
    };
    ground_program_update(h.epoch, h.broker_program_id, h.step + 1);
    h.tick();
    CHECK(body.read_input_world_move().x == 0);
    ground_program_update(h.epoch, h.broker_program_id, h.step + 1);
    h.tick();
    CHECK(body.read_input_world_move().x == -1);
    CHECK(ground_ready(h.epoch) && g_last_ground_cap == KILN_CAP_REASON_NONE);
    g_ground_covered = false;
    CHECK(ground_submit(kOwner, &command, &result) == KILN_OK && result == KILN_GROUND_UNAVAILABLE);
    ground_program_update(h.epoch, h.broker_program_id, h.step + 1);
    CHECK(!ground_ready(h.epoch) && g_last_ground_cap == KILN_CAP_REASON_FAULTED);
    CHECK(ground_submit(kOwner, &command, &result) == KILN_OK && result == KILN_GROUND_UNAVAILABLE);
    ground_program_update(h.epoch + 1, h.broker_program_id, h.step + 2);
    CHECK(!ground_ready(h.epoch + 1) && g_last_ground_cap == KILN_CAP_REASON_FAULTED);
    g_ground_covered = true;
    ground_program_update(0, 0, 0);
}
void test_jump_capability_on_world_change() {
    Harness h;
    auto& world = h.world_api;
    world.component_hash = [](KilnStr) -> uint32_t { return 1; };
    world.game_program_find = [](uint32_t, KilnStr) { return 3; };
    world.game_program_list = [](uint32_t, int32_t, int32_t, KilnStr* names, uint32_t capacity) {
        if (capacity < 2) return -1;
        names[0] = {"Actor", 5};
        names[1] = {"ActorInput", 10};
        return 2;
    };
    world.game_program_contract = [](uint32_t, int32_t, uint32_t* hash, char*, uint32_t, uint32_t*) -> KilnResult {
        *hash = 0x334e9f22;
        return KILN_OK;
    };
    world.game_program_wrap = [](KilnOwner, uint32_t, int32_t, int32_t, int32_t, KilnWrapStageFn, void*, KilnHandle* out) -> KilnResult {
        *out = 7;
        return KILN_OK;
    };
    world.game_program_unwrap = [](KilnHandle) -> KilnResult { return KILN_OK; };
    world.game_wrap_info = [](KilnHandle, KilnGameWrapInfo* out) -> KilnResult {
        out->state = KILN_WRAP_ACTIVE;
        return KILN_OK;
    };
    world.game_slice_iterate = [](KilnGameSlice*, KilnSliceEntityFn, void*) -> KilnResult { return KILN_OK; };
    world.game_slice_slot = [](KilnGameSlice*, const uint64_t*, int32_t, int32_t, uint32_t*, uint8_t*) -> void* { return nullptr; };
    world.game_slice_mark = [](KilnGameSlice*, const uint64_t*, int32_t, int32_t) -> KilnResult { return KILN_OK; };
    world.game_slice_run_original = [](KilnGameSlice*) -> KilnResult { return KILN_OK; };
    CHECK(ground_jump_init(&world));
    KilnTickInfo tick{};
    tick.clock = tick.clock_period = 1;
    ground_jump_pre(1, &tick);
    CHECK(g_last_jump_cap == KILN_CAP_REASON_NONE);
    // The host can change worlds without an intervening Pre on an empty server.
    world.game_program_find = [](uint32_t, KilnStr) { return -1; };
    ground_jump_pre(2, &tick);
    CHECK(g_last_jump_cap == KILN_CAP_REASON_SESSION);
    world.game_program_find = [](uint32_t, KilnStr) { return 3; };
    ground_jump_pre(2, &tick);
    CHECK(g_last_jump_cap == KILN_CAP_REASON_NONE);
    ground_jump_pre(0, nullptr);
}

void test_ground_program_dependencies() {
    Harness h;
    std::string why;
    auto& world = h.world_api;
    world.component_hash = [](KilnStr) -> uint32_t { return 1; };
    world.read_other = [](KilnProgramCtx*, uint64_t, KilnEntity, uint32_t*) -> const void* { return nullptr; };
    world.in_program = []() -> uint32_t { return 0; };
    h.fail_slot = true;
    CHECK(!program_register(&world, &why) && !h.program_each);
    CHECK(!ground_program_register(&world, &why) && !h.program_each);
    h.fail_slot = false;
    world.component_hash = &Harness::world_hash;
    h.missing_hash = "DynamicLocomotion";
    CHECK(!ground_program_register(&world, &why) && !h.program_each);
    world.component_hash = [](KilnStr) -> uint32_t { return 1; };
    world.in_program = nullptr;
    CHECK(!program_register(&world, &why) && !h.program_each);
    world.in_program = []() -> uint32_t { return 0; };
    world.header.size = offsetof(KilnWorldApi, in_program);
    CHECK(!program_register(&world, &why) && !h.program_each);
    world.header.size = sizeof world;
    CHECK(program_register(&world, &why));
    CHECK(control_phase() == KILN_OK);
    world.in_program = []() -> uint32_t { return 1; };
    CHECK(control_phase() == KILN_ERR_WRONG_THREAD);
    uint32_t id = 0;
    h.program_state_val = KILN_PROGRAM_PENDING;
    CHECK(program_state(&id) == KILN_PROGRAM_PENDING && id == 0);
    h.program_state_val = KILN_PROGRAM_ACTIVE;
    CHECK(program_state(&id) == KILN_PROGRAM_ACTIVE && id == h.program_engine_id);
}
// The landing answer: prepared by the server, one body per step, and only OK is a yes.
void test_landing_checks() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    auto& body = h.add_entity(3100);
    body.position = {0, 5, 0};
    body.velocity = {};
    const auto a = h.authority_of(h.grant_lease(3100));
    const auto profile = h.hover_profile();
    KilnFlightState s{}; s.size = sizeof s;
    CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
    // Nothing has been looked at yet.
    auto c = h.check(a);
    CHECK(c.refusal == KILN_LANDING_PENDING && c.step == 0 && c.flags == 0);
    h.tick();
    c = h.check(a);
    CHECK(c.refusal == KILN_LANDING_OK && c.step == h.step && c.flags == KILN_LANDING_CHECK_SITE);
    CHECK(c.site.x == 0 && c.site.y == 0 && c.site.z == 0);
    CHECK(h.read(a).landing.refusal == KILN_LANDING_OK && h.water_calls > 0);

    // Each body at most every sixth step; then the next look sees the change. Every refusal by its own reason.
    const auto looked = [&](int steps = 6) {
        h.tick(steps);
        return h.check(a).refusal;
    };
    const uint32_t calls = h.volume_calls;
    h.tick(5);
    CHECK(h.volume_calls == calls);
    h.tick();
    CHECK(h.volume_calls == calls + 1);
    h.volume_clear = false;
    CHECK(looked() == KILN_LANDING_BLOCKED);
    h.volume_clear = true;
    h.volume_reason = "ColliderRegistrationUnverified";
    h.volume_written = 1;  // residency and voxels proven, the game's registration isn't
    CHECK(looked() == KILN_LANDING_OK);
    h.volume_written = 2;
    CHECK(looked() == KILN_LANDING_NOT_LOADED);
    h.volume_written = 1;
    h.volume_reason = "ColliderResidencyUnverified";
    CHECK(looked() == KILN_LANDING_NOT_LOADED);
    h.volume_reason = "VoxelVolumeNotLoaded";
    CHECK(looked() == KILN_LANDING_NOT_LOADED);
    // A busy query leaves the last answer in place.
    h.volume_reason = "BudgetExceeded";
    CHECK(looked() == KILN_LANDING_NOT_LOADED);
    h.volume_reason = nullptr;
    h.volume_written = 3;
    CHECK(looked() == KILN_LANDING_OK);

    // Water at the place; a host that can't read water is said so, only with OK.
    h.water_wet = true;
    CHECK(looked() == KILN_LANDING_WATER);
    h.water_wet = false;
    h.water_rc = KILN_ERR_UNAVAILABLE;
    CHECK(looked() == KILN_LANDING_OK);
    CHECK(h.check(a).flags == (KILN_LANDING_CHECK_SITE | KILN_LANDING_CHECK_WATER_NOT_CHECKED));
    h.volume_clear = false;
    CHECK(looked() == KILN_LANDING_BLOCKED && h.check(a).flags == KILN_LANDING_CHECK_SITE);
    h.volume_clear = true;
    h.water_rc = KILN_OK;
    CHECK(looked() == KILN_LANDING_OK && h.check(a).flags == KILN_LANDING_CHECK_SITE);

    // The four corners and the middle.
    h.floor_at = [](double x, double z, double* y) { return *y = 0, !(x > 0.1 && z > 0.1); };
    CHECK(looked() == KILN_LANDING_UNEVEN);
    h.floor_at = [](double x, double, double* y) { return *y = x < -0.1 ? 1.0 : 0, true; };
    CHECK(looked() == KILN_LANDING_UNEVEN);
    h.floor_at = [](double x, double, double* y) { return *y = x < -0.1 ? -0.2 : 0, true; };
    CHECK(looked() == KILN_LANDING_OK);
    h.floor_at = nullptr;
    h.ray_reason = "NotLoaded";
    CHECK(looked() == KILN_LANDING_NOT_LOADED);
    h.ray_reason = nullptr;
    CHECK(looked() == KILN_LANDING_OK);
    body.position = {0, 40, 0};
    CHECK(looked(1) == KILN_LANDING_NO_GROUND);
    h.voxel_hit = false;
    body.position = {0, 5, 0};
    CHECK(looked(6) == KILN_LANDING_NO_GROUND);
    h.voxel_hit = true;
    h.tick(6);

    // A chosen place: looked at once asked, within 3 m to the side and 32 m down.
    const KilnVec3 site{1.5, 0, 0};
    c = h.check(a, KILN_LAND_SETTLE, &site);
    CHECK(c.refusal == KILN_LANDING_PENDING && c.step == 0);
    h.tick(6);
    c = h.check(a, KILN_LAND_SETTLE, &site);
    CHECK(c.refusal == KILN_LANDING_OK && c.site.x == 1.5 && c.site.y == 0);
    for (const KilnVec3 far : {KilnVec3{4, 0, 0}, KilnVec3{0, 6, 0}, KilnVec3{0, -28, 0}})
        CHECK(h.check(a, KILN_LAND_SETTLE, &far).refusal == KILN_LANDING_TOO_FAR);
    // Right below is still answered beside it.
    CHECK(h.check(a).refusal == KILN_LANDING_OK && h.check(a).site.x == 0);
    // An answer is at most half a second old.
    h.volume_reason = "BudgetExceeded";
    h.tick(31);
    CHECK(h.check(a).refusal == KILN_LANDING_PENDING);
    h.volume_reason = nullptr;

    // Not flying, not yours, not there: never a yes. Nor on an error return.
    CHECK(h.landing_call(a, false, -1, nullptr, kOther).refusal == KILN_LANDING_NO_AUTHORITY);
    KilnLandingCheck bad{};
    bad.size = sizeof bad;
    bad.refusal = KILN_LANDING_OK;
    KilnFlightLanding l{};
    l.size = sizeof l;
    l.style = 9;
    CHECK(flight_check_landing(kOwner, &a, &l, &bad) == KILN_ERR_INVALID_ARGUMENT && bad.refusal != KILN_LANDING_OK);
    bad.refusal = KILN_LANDING_OK;
    CHECK(flight_land_checked(kOwner, nullptr, nullptr, &bad) == KILN_ERR_INVALID_ARGUMENT && bad.refusal != KILN_LANDING_OK);

    auto& walker = h.add_entity(3101);
    walker.actor_flags = kReadyBit | kGroundedBit;
    walker.position = {20, 0, 0};
    const auto w = h.authority_of(h.grant_lease(3101));
    CHECK(h.check(w).refusal == KILN_LANDING_NOT_FLYING && h.land(w).refusal == KILN_LANDING_NOT_FLYING);

    // A flyer without a take-off of Kiln's is looked at once someone asks.
    auto& wild = h.add_entity(3102);
    wild.position = {40, 2, 0};
    const auto v = h.authority_of(h.grant_lease(3102));
    CHECK(h.check(v).refusal == KILN_LANDING_PENDING);
    h.tick(2);
    CHECK(h.check(v).refusal == KILN_LANDING_OK);
}

// The flyer, its rider and everything else on it don't stand in its own way; a stranger does.
void test_landing_exclusions() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    CHECK(h.watch_fn != nullptr);
    h.add_entity(3110).position = {0, 5, 0};
    for (const KilnEntity e : {3111u, 3112u, 3113u}) h.add_entity(e);
    h.relation(KILN_ATTACH_ATTACHED, 1, 3110, 3111);  // the rider
    h.relation(KILN_ATTACH_ATTACHED, 2, 3111, 3112);  // something the rider carries
    h.relation(KILN_ATTACH_ATTACHED, 3, 3113, 3110);  // the flyer hangs on another: that one stays in the way
    h.check(flying(h, 3110, h.hover_profile()));
    h.tick(1);
    std::vector<KilnEntity> ex = h.last_volume_exclusions;
    std::sort(ex.begin(), ex.end());
    CHECK((ex == std::vector<KilnEntity>{3110, 3111, 3112}));
    h.relation(KILN_ATTACH_FINAL_END, 1, 3110, 3111);
    h.tick(6);
    CHECK((h.last_volume_exclusions == std::vector<KilnEntity>{3110}));
}

// One look per server step, of two that waited alike the body closest to the ground first, each at most every sixth step.
void test_look_schedule() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    const KilnEntity bodies[] = {3120, 3121, 3122};
    const float heights[] = {20, 5, 60};
    std::vector<KilnFlightAuthority> leases;
    const auto profile = h.hover_profile();
    for (int i = 0; i < 3; ++i) {
        h.add_entity(bodies[i]).position = {i * 10.0, heights[i], 0};
        leases.push_back(h.authority_of(h.grant_lease(bodies[i])));
    }
    for (const auto& a : leases) {
        KilnFlightState s{}; s.size = sizeof s;
        CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK);
        CHECK(h.check(a).refusal == KILN_LANDING_PENDING);
    }
    std::vector<KilnEntity> order;
    for (int i = 0; i < 12; ++i) {
        const uint32_t before = h.volume_calls;
        h.tick();
        CHECK(h.volume_calls <= before + 1);
        if (h.volume_calls != before) order.push_back(h.last_volume_excluded);
    }
    CHECK((order == std::vector<KilnEntity>{3121, 3120, 3121, 3120}));  // above 35 m: no look
    CHECK(h.check(leases[2]).refusal == KILN_LANDING_NO_GROUND);
}

constexpr double kPi = 3.14159265358979323846;

// A plane through the origin that falls by `degrees` towards `eighth` (eighths of a turn from +x).
void plane(Harness& h, double degrees, int eighth) {
    const double slope = std::tan(degrees * kPi / 180), x = std::cos(eighth * kPi / 4), z = std::sin(eighth * kPi / 4);
    h.floor_at = [=](double px, double pz, double* y) { return *y = -slope * (px * x + pz * z), true; };
}

// Settle lands wherever the creature can stand: hills, stairs, roofs and single blocks, not only level ground.
void test_landing_natural_ground() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    auto& body = h.add_entity(3200);
    body.position = {0, 5, 0};
    body.velocity = {};
    body.collider_width = 1.0f;  // half width 0.5: what it climbs is max(0.6, 1.41 * 0.5) = 0.705
    const auto a = flying(h, 3200, h.hover_profile());
    CHECK(h.check(a).refusal == KILN_LANDING_PENDING);
    const auto looked = [&](int style = -1) {
        h.tick(6);
        return h.check(a, style).refusal;
    };
    const auto lower = [&] { return h.last_volume_center.y - h.last_volume_half_extents.y; };
    const auto upper = [&] { return h.last_volume_center.y + h.last_volume_half_extents.y; };

    // Level ground: the box starts on the first 0.5 m cell boundary above what the body steps over.
    CHECK(looked() == KILN_LANDING_OK);
    CHECK(std::abs(h.last_volume_half_extents.x - 0.5) < 1e-4 && std::abs(h.last_volume_half_extents.z - 0.5) < 1e-4);
    CHECK(std::abs(lower() - (0.5 + 1.0 / 512)) < 1e-6 && std::abs(upper() - (1.8 + 0.63)) < 1e-4);

    // Hills up to 45 degrees, whichever way they fall; the hill itself is not in the box.
    for (const double degrees : {5.0, 15.0, 30.0, 44.0}) {
        for (int eighth = 0; eighth < 8; ++eighth) {
            plane(h, degrees, eighth);
            CHECK(looked() == KILN_LANDING_OK);
            const double slope = std::tan(degrees * kPi / 180);
            const double rise = slope * (std::abs(std::cos(eighth * kPi / 4)) + std::abs(std::sin(eighth * kPi / 4)));
            CHECK(lower() >= rise * 1.0 - 1e-6 && upper() >= lower() + 0.5 - 1e-6);
        }
    }
    plane(h, 50, 0);
    CHECK(looked() == KILN_LANDING_UNEVEN);
    plane(h, 50, 3);
    CHECK(looked() == KILN_LANDING_UNEVEN);
    // A creature that slides earlier lands on less: slidingAngle - 5.
    body.sliding_angle = 40;
    plane(h, 34, 0);
    CHECK(looked() == KILN_LANDING_OK);
    plane(h, 37, 0);
    CHECK(looked() == KILN_LANDING_UNEVEN);
    plane(h, 37, 1);
    CHECK(looked() == KILN_LANDING_UNEVEN);
    body.sliding_angle = 80;  // the flyers': still no steeper than 45
    plane(h, 50, 0);
    CHECK(looked() == KILN_LANDING_UNEVEN);
    body.sliding_angle = -1;
    plane(h, 44, 0);
    CHECK(looked() == KILN_LANDING_OK);

    // Half the width to each side, not the width: what is 0.7 m from the middle doesn't count.
    const auto beyond = [&](double edge, double height) {
        h.floor_at = [=](double x, double, double* y) { return *y = x > edge ? height : 0, true; };
        return looked();
    };
    CHECK(beyond(0.7, -5) == KILN_LANDING_OK && beyond(0.45, -5) == KILN_LANDING_UNEVEN);
    CHECK(beyond(0.7, 3) == KILN_LANDING_OK && beyond(0.45, 3) == KILN_LANDING_UNEVEN);

    // One block or hole under one corner is no slope; higher than the creature climbs is uneven.
    const auto corner = [&](double height) {
        h.floor_at = [=](double x, double z, double* y) { return *y = x > 0.3 && z > 0.3 ? height : 0, true; };
        return looked();
    };
    CHECK(corner(0.6) == KILN_LANDING_OK && corner(-0.6) == KILN_LANDING_OK);
    CHECK(lower() >= 0.5);
    CHECK(corner(0.8) == KILN_LANDING_UNEVEN && corner(-0.8) == KILN_LANDING_UNEVEN);
    body.step_voxels = 0.85f;
    CHECK(corner(0.8) == KILN_LANDING_OK && corner(-0.8) == KILN_LANDING_OK);
    body.step_voxels = 0.6f;
    h.floor_at = [](double x, double, double* y) { return *y = std::floor(x / 0.5) * 0.5, true; };  // stairs
    CHECK(looked() == KILN_LANDING_OK);
    h.floor_at = [](double x, double z, double* y) { return *y = 0, !(x > 0.3 && z > 0.3); };  // the edge of a roof
    CHECK(looked() == KILN_LANDING_UNEVEN);
    h.floor_at = nullptr;

    // Anything in the space above blocks, a partly filled cell too: it was read.
    h.volume_clear = false;
    CHECK(looked() == KILN_LANDING_BLOCKED);
    h.volume_clear = true;
    h.volume_reason = "VoxelVolumeUncertain";
    h.volume_written = 0;
    CHECK(looked() == KILN_LANDING_BLOCKED);
    h.volume_reason = nullptr;
    h.volume_written = 3;
    // Props the body steps over aren't asked about, and a low body still gets half a metre of box.
    body.step_props = 1.2f;
    CHECK(looked() == KILN_LANDING_OK && lower() >= 1.2);
    body.step_props = 0.35f;
    body.collider_height = 0.3f;
    CHECK(looked() == KILN_LANDING_OK && std::abs(upper() - lower() - 0.5) < 1e-6);
    body.collider_height = 1.8f;

    // A run lands on everything that is ground.
    plane(h, 60, 0);
    CHECK(looked(KILN_LAND_RUNNING) == KILN_LANDING_OK && h.check(a).refusal == KILN_LANDING_UNEVEN);
    h.floor_at = nullptr;
}

// The same through `land`, down to standing.
void test_landing_on_natural_ground() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    auto& body = h.add_entity(3210);
    body.position = {0, 12, 0};
    body.velocity = {};
    body.collider_width = 1.0f;
    body.collider_height = 1.0f;  // release 0.35 m
    body.collider_ground_distance = 3;
    h.floor_y = h.cell_surface = 10.3;  // the surface lies inside a cell
    const auto a = flying(h, 3210, h.hover_profile());
    CHECK(h.check(a).refusal == KILN_LANDING_PENDING);
    const auto hover = [&](int n, uint32_t clock = 1) {
        for (int i = 0; i < n; ++i) {
            h.tick(1, clock);
            h.invoke_store(false, 3210);
            h.invoke_store(true, 3210);
        }
    };
    hover(8);
    CHECK(h.check(a).refusal == KILN_LANDING_OK);
    CHECK(h.land(a).refusal == KILN_LANDING_OK);
    body.position = {0, 10.4f, 0};
    body.collider_ground_distance = 0.1f;
    hover(2);
    CHECK(h.stops() == 1);
    body.actor_flags = kReadyBit | kGroundedBit;
    h.tick();
    CHECK(h.inspect(a).phase == KILN_FLIGHT_GROUNDED);

    // 0.25 m beside the site on a slope of 30 degrees: the site's height follows the ground.
    h.cell_surface = -1e9;
    h.floor_y = 0;
    plane(h, 30, 0);
    const auto take_off = [&](float y) {
        body.actor_flags = kReadyBit | kFlyingBit;
        body.position = {0, y, 0};
        body.collider_ground_distance = 3;
        KilnFlightState s{}; s.size = sizeof s;
        const auto profile = h.hover_profile();
        CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
        hover(8);
    };
    take_off(2);
    CHECK(h.land(a).refusal == KILN_LANDING_OK);
    body.position = {-0.25f, 1, 0};  // the ground here is 0.144 above the site's
    hover(20, 10);
    CHECK(h.inspect(a).phase == KILN_FLIGHT_LANDING && h.inspect(a).result == KILN_FLIGHT_ACCEPTED && h.stops() == 1);
    body.position = {-0.1f, 0.3f, 0};
    body.collider_ground_distance = 0.24f;
    hover(2);
    CHECK(h.stops() == 2);
    // Standing is landed, wherever it came to rest: no second check of place or speed.
    body.actor_flags = kReadyBit | kGroundedBit;
    body.position = {0.5f, -0.29f, 0};
    body.velocity = {0.5f, 0, 0};
    h.floor_at = nullptr;
    h.volume_clear = false;
    h.tick();
    CHECK(h.inspect(a).phase == KILN_FLIGHT_GROUNDED && h.inspect(a).result == KILN_FLIGHT_ACCEPTED);
    h.volume_clear = true;
    body.velocity = {};

    // Contact with something above the earth (a low rock) is a touchdown.
    take_off(2);
    CHECK(h.land(a).refusal == KILN_LANDING_OK);
    body.position = {0, 0.5f, 0};
    body.collider_ground_distance = 0.03f;
    hover(3);
    CHECK(h.stops() == 2);
    body.collider_ground_distance = 0.02f;
    body.velocity = {0, -1, 0};  // still coming down
    hover(3);
    CHECK(h.stops() == 2);
    body.velocity = {};
    hover(2);
    CHECK(h.stops() == 3);
}

// A landing at a run over slopes: only water and missing ground break it off.
void test_running_on_slopes() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    auto& body = h.add_entity(3220);
    body.position = {0, 2, 0};
    body.velocity = {12, 0, 0};
    body.collider_ground_distance = 2;
    const auto a = flying(h, 3220, h.momentum_profile(20, 8, 20, 24, 2, 90));
    const auto step = [&] {
        h.tick();
        h.invoke_store(false, 3220);
        return h.invoke_store(true, 3220).velocity;
    };
    step();
    step();

    // Down a slope of 30 degrees the ground falls away under it: that fall is added to the 3 m/s, or it never touches.
    plane(h, 30, 0);
    CHECK(h.land(a, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
    step();
    auto v = step();
    const double fall = 12 * std::tan(30 * kPi / 180);
    CHECK(v.x == 12 && v.z == 0 && std::abs(v.y + 3 + fall) < 0.05);
    // Over ground too steep to stand on it goes on: the engine decides what happens on contact.
    plane(h, 60, 0);
    step();
    CHECK(h.read(a).phase == KILN_FLIGHT_LANDING);
    // Uphill the ground ahead is above the feet. It stops on contact.
    plane(h, 60, 4);
    body.position = {0, 0.2f, 0};
    body.collider_ground_distance = 0.2f;
    v = step();
    CHECK(h.read(a).phase == KILN_FLIGHT_LANDING && v.y == -3);
    body.collider_ground_distance = 0.01f;
    step();
    CHECK(h.stops() == 1);
    CHECK(h.cancel(a).phase == KILN_FLIGHT_LANDING);
    body.actor_flags = kReadyBit | kGroundedBit;
    h.tick();
    CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED);

    // Water and no ground one step ahead do break it off.
    h.floor_at = nullptr;
    body.actor_flags = kReadyBit | kFlyingBit;
    body.position = {0, 2, 0};
    body.collider_ground_distance = 2;
    KilnFlightState s{}; s.size = sizeof s;
    const auto profile = h.momentum_profile(20, 8, 20, 24, 2, 90);
    CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
    step();
    step();
    for (const bool water : {true, false}) {
        CHECK(h.land(a, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
        step();
        CHECK(h.read(a).phase == KILN_FLIGHT_LANDING);
        if (water)
            h.water_wet = true;
        else
            h.floor_at = [](double x, double, double* y) { return *y = 0, x < 0.1; };
        step();
        const auto r = h.read(a);
        CHECK(r.phase == KILN_FLIGHT_AIRBORNE &&
              r.landing_broken == (water ? uint32_t{KILN_LANDING_WATER} : uint32_t{KILN_LANDING_NO_GROUND}));
        h.water_wet = false;
    }
}

// Flown with velocity orders that end with the landing, it sinks by itself like one that never had any.
void test_running_down_a_slope_after_orders() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    auto& body = h.add_entity(3221);
    body.position = {0, 2, 0};
    body.velocity = {12, 0, 0};
    body.collider_ground_distance = 2;
    const auto a = flying(h, 3221, h.momentum_profile(20, 8, 20, 24, 2, 90));
    plane(h, 30, 0);
    CHECK(h.fly(a, {12, -1, 0}) == KILN_FLIGHT_ACCEPTED);
    CHECK(h.land(a, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
    const auto step = [&] {
        h.tick();
        return h.invoke_store(true, 3221).velocity;
    };
    CHECK(step().y == -1);  // the last order still counts for its step
    for (int i = 0; i < 3; ++i) {
        const auto v = step();
        CHECK(v.x == 12 && std::abs(v.y + 3 + 12 * std::tan(30 * kPi / 180)) < 0.05);
    }
}

// land starts from a fresh yes; cancel_landing and a broken-off landing fly on.
void test_checked_landing() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    auto& body = h.add_entity(3130);
    body.position = {0, 2, 0};
    body.velocity = {};
    body.collider_ground_distance = 3;
    const auto a = h.authority_of(h.grant_lease(3130));
    const auto profile = h.hover_profile();
    KilnFlightState s{}; s.size = sizeof s;
    CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK);
    CHECK(h.land(a).refusal == KILN_LANDING_PENDING);
    const auto hover = [&](int n) {
        for (int i = 0; i < n; ++i) {
            h.tick();
            h.invoke_store(false, 3130);
            h.invoke_store(true, 3130);
        }
    };
    hover(3);
    CHECK(h.land(a).refusal == KILN_LANDING_OK);
    CHECK(h.inspect(a).phase == KILN_FLIGHT_LANDING);
    CHECK(h.check(a).refusal == KILN_LANDING_NOT_FLYING && h.land(a).refusal == KILN_LANDING_NOT_FLYING);
    // The volume answer holds for six steps of the approach.
    const uint32_t calls = h.volume_calls;
    hover(12);
    CHECK(h.volume_calls >= calls + 1 && h.volume_calls <= calls + 3);
    CHECK(h.stops() == 0 || h.stops() == 1);
    // Cancel: flies on, nothing was broken by itself.
    body.position = {0, 2, 0};
    CHECK(h.cancel(a).phase == KILN_FLIGHT_AIRBORNE);
    CHECK(h.read(a).landing_broken == KILN_LANDING_PENDING && h.read(a).result == KILN_FLIGHT_ACCEPTED);

    // Broken off by itself: the reading says why until the next landing.
    hover(8);
    CHECK(h.land(a).refusal == KILN_LANDING_OK);
    h.volume_clear = false;
    for (int i = 0; i < 14; ++i) {
        h.tick(1, 10);
        h.invoke_store(true, 3130);
    }
    auto r = h.read(a);
    CHECK(r.phase == KILN_FLIGHT_AIRBORNE && r.result == KILN_FLIGHT_LANDING_ABORTED && r.landing_broken == KILN_LANDING_BLOCKED);
    CHECK(h.cancel(a).phase == KILN_FLIGHT_AIRBORNE && h.read(a).landing_broken == KILN_LANDING_PENDING);
    h.volume_clear = true;
    hover(8);
    CHECK(h.land(a).refusal == KILN_LANDING_OK && h.read(a).landing_broken == KILN_LANDING_PENDING);
    CHECK(h.cancel(a).phase == KILN_FLIGHT_AIRBORNE);

    // Stop event sent: the engine has the touchdown, cancel does nothing.
    body.position = {0, 0.2f, 0};
    body.collider_ground_distance = 0;
    hover(8);
    const size_t before = h.stops();
    CHECK(h.land(a).refusal == KILN_LANDING_OK);
    hover(3);
    CHECK(h.stops() == before + 1);
    CHECK(h.cancel(a).phase == KILN_FLIGHT_LANDING && h.cancel(a).result == KILN_FLIGHT_NOT_READY);
}

// A landing at a run touches first and stops then; the mod's orders count until the flying flag is gone.
void test_running_landing() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    auto& body = h.add_entity(3140);
    body.position = {0, 2, 0};
    body.velocity = {12, 0, 0};
    body.collider_ground_distance = 2;
    const auto a = h.authority_of(h.grant_lease(3140));
    const auto profile = h.momentum_profile(20, 8, 20, 24, 2, 90);
    KilnFlightState s{}; s.size = sizeof s;
    CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK);
    const auto step = [&] {
        h.tick();
        h.invoke_store(false, 3140);
        return h.invoke_store(true, 3140).velocity;
    };
    step();
    step();
    CHECK(h.land(a, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
    // Without an order: the speed over ground stays, 3 m/s down.
    auto v = step();
    CHECK(v.x == 12 && v.y == -3 && v.z == 0);
    CHECK(h.read(a).phase == KILN_FLIGHT_LANDING && flight_owns_body(3140));
    CHECK(h.fly(a, {10, -2, 0}) == KILN_FLIGHT_ACCEPTED);
    v = step();
    CHECK(v.x == 10 && v.y == -2);
    CHECK(h.drive(a, {1, 0, 0}) == KILN_FLIGHT_NOT_READY);
    body.position = {0, 0.5f, 0};
    body.collider_ground_distance = 0.5f;
    step();
    CHECK(h.stops() == 0);
    body.collider_ground_distance = 0.02f;
    step();
    CHECK(h.stops() == 1);
    // Still flagged flying (an action may hold the engine): the order counts, the stop isn't sent twice.
    body.action_active = true;
    CHECK(h.fly(a, {11, 0, 0}) == KILN_FLIGHT_ACCEPTED);
    v = step();
    CHECK(v.x == 11 && h.stops() == 1 && h.read(a).phase == KILN_FLIGHT_LANDING);
    body.action_active = false;
    body.actor_flags = kReadyBit | kGroundedBit;
    h.tick();
    CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED && !flight_owns_body(3140));
    CHECK(h.invoke_store(true, 3140).velocity.x == 99);
    // A landing at a run on a body that has landed is refused, and takes nothing off again.
    CHECK(h.land(a, KILN_LAND_RUNNING).refusal == KILN_LANDING_NOT_FLYING);
    CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED && !flight_owns_body(3140));

    // Skimming within 0.3 m without contact for 10 steps: stopped there, never higher.
    auto& skim = h.add_entity(3141);
    skim.position = {0, 0.4f, 0};
    skim.velocity = {12, 0, 0};
    skim.collider_ground_distance = 0.31f;
    const auto b = flying(h, 3141, profile);
    CHECK(h.land(b, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
    const size_t before = h.stops();
    h.tick(15);
    CHECK(h.stops() == before);
    skim.collider_ground_distance = 0.3f;
    h.tick(9);
    CHECK(h.stops() == before);
    h.tick();
    CHECK(h.stops() == before + 1);
    // The ground gone after the stop: it falls on, still landing, until it touches.
    skim.actor_flags = kReadyBit;
    h.tick();
    CHECK(h.read(b).phase == KILN_FLIGHT_LANDING);
    skim.actor_flags = kReadyBit | kGroundedBit;
    h.tick();
    CHECK(h.read(b).phase == KILN_FLIGHT_GROUNDED);

    // Over an edge into water nothing is ever touched: after 10 s that is a fall, not a landing.
    auto& edge = h.add_entity(3144);
    edge.position = {0, 0.4f, 0};
    edge.collider_ground_distance = 0;
    const auto e = flying(h, 3144, profile);
    CHECK(h.land(e, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
    h.tick();
    edge.actor_flags = kReadyBit;
    h.tick(59, 10);
    CHECK(h.read(e).phase == KILN_FLIGHT_LANDING);
    h.tick(3, 10);
    CHECK(h.read(e).phase == KILN_FLIGHT_FALLING && !flight_owns_body(3144));

    // No contact for 5 s: it flies on, and says so.
    auto& high = h.add_entity(3142);
    high.position = {0, 2, 0};
    high.velocity = {12, 0, 0};
    high.collider_ground_distance = 2;
    const auto c = flying(h, 3142, profile);
    CHECK(h.land(c, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
    h.tick(29, 10);
    CHECK(h.read(c).phase == KILN_FLIGHT_LANDING);
    h.tick(2, 10);
    auto r = h.read(c);
    CHECK(r.phase == KILN_FLIGHT_AIRBORNE && r.result == KILN_FLIGHT_LANDING_ABORTED && r.landing_broken == KILN_LANDING_NO_GROUND);

    // Water ahead of the way, close to it: broken off at once. Cancel flies on without a reason.
    CHECK(h.land(c, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
    CHECK(h.cancel(c).phase == KILN_FLIGHT_AIRBORNE && h.read(c).landing_broken == KILN_LANDING_PENDING);
    CHECK(h.land(c, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
    h.water_wet = true;
    h.tick();
    r = h.read(c);
    CHECK(r.phase == KILN_FLIGHT_AIRBORNE && r.landing_broken == KILN_LANDING_WATER);
    CHECK(h.land(c, KILN_LAND_RUNNING).refusal == KILN_LANDING_WATER);
    h.water_wet = false;

    // A bad surface one step ahead must leave an engine-flown body under engine control.
    auto& wild = h.add_entity(3149);
    wild.position = {0, 2, 0};
    const auto watch = h.authority_of(h.grant_lease(3149));
    CHECK(h.read(watch).result == KILN_FLIGHT_NOT_STARTED);
    h.water_wet = true;
    CHECK(h.land(watch, KILN_LAND_RUNNING).refusal == KILN_LANDING_WATER);
    CHECK(h.read(watch).result == KILN_FLIGHT_NOT_STARTED);
    h.water_wet = false;

    // A body with a touchdown sequence stands still while it plays: no landing at a run for it.
    auto& slow = h.add_entity(3143);
    slow.position = {0, 2, 0};
    slow.touchdown_sequence = true;
    const auto d = flying(h, 3143, profile);
    CHECK(h.check(d, KILN_LAND_RUNNING).refusal == KILN_LANDING_UNAVAILABLE);
    CHECK(h.land(d, KILN_LAND_RUNNING).refusal == KILN_LANDING_UNAVAILABLE);
    CHECK(h.read(d).phase == KILN_FLIGHT_AIRBORNE);
    for (int i = 0; i < 3; ++i) {
        h.tick();
        h.invoke_store(false, 3143);
        h.invoke_store(true, 3143);
    }
    CHECK(h.land(d, KILN_LAND_SETTLE).refusal == KILN_LANDING_OK);
}
}  // namespace

namespace kcc {
void ground_report(uint32_t reason, const std::string&) { g_last_ground_cap = reason; }
void jump_report(uint32_t reason, const std::string&) { g_last_jump_cap = reason; }
}

namespace {

// The body's nose (positive: down) and roll as an outsider reads them from a rotation, in degrees.
double nose_of(const Quat& q) {
    const Quat f = mul(mul(q, Quat{0, 0, 1, 0}), Quat{-q.x, -q.y, -q.z, q.w});
    return std::asin(std::clamp(-f.y, -1.f, 1.f)) * 180 / kPi;
}
double roll_of(const Quat& q) {
    const Quat back{-q.x, -q.y, -q.z, q.w};
    const Quat right = mul(mul(q, Quat{1, 0, 0, 0}), back), up = mul(mul(q, Quat{0, 1, 0, 0}), back);
    return std::atan2(right.y, up.y) * 180 / kPi;
}

// A flying body at 30 m with a hover flight.
struct Tilted {
    Harness h;
    FakeEntity* body = nullptr;
    KilnFlightAuthority a{};
    explicit Tilted(bool attitude_ok = true) {
        CHECK(h.register_flight(true, true, true, true, attitude_ok));
        body = &h.add_entity(3060);
        body->position = {0, 30, 0};
        a = flying(h, 3060, h.hover_profile());
    }
};

void test_attitude_written_with_orders() {
    Tilted t;
    auto& h = t.h;
    auto& body = *t.body;
    auto& other = h.add_entity(3061);
    other.orientation = turned(10, 0, 20);  // rolled by something that isn't Kiln
    const Quat banked = turned(100, 30, 45);
    CHECK(h.fly(t.a, {5, 0, 0}) == KILN_FLIGHT_ACCEPTED);
    h.tick();
    CHECK(h.turning.wraps == 0 && h.turning.marks == 0);  // nothing is wrapped until an attitude is ordered
    CHECK(h.tilt(t.a, banked) == KILN_FLIGHT_ACCEPTED);
    CHECK(degrees_between(body.orientation, Quat{}) < 0.01);  // the call itself writes nothing
    h.tick();
    CHECK(h.turning.wraps == 1 && degrees_between(body.orientation, banked) < 0.01);
    CHECK(h.invoke_store(true, 3060).velocity.x == 5);
    // The engine turns the body back every step; each step with an order writes it again, at once, at any size.
    h.turning.engine = [&](FakeEntity& e) { if (&e == &body) e.orientation = turned(100, 0, 0); };
    for (const Quat q : {banked, turned(-30, -80, 120), turned(170, 5, -60)}) {
        const auto marks = h.turning.marks;
        CHECK(h.tilt(t.a, q) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        CHECK(h.turning.marks == marks + 1 && degrees_between(body.orientation, q) < 0.01);
    }
    h.turning.engine = nullptr;
    // Only in the stage on actor_rotation: without it, nothing changes the body.
    CHECK(h.tilt(t.a, banked) == KILN_FLIGHT_ACCEPTED);
    const Quat before = body.orientation;
    h.tick(1, 1, false);
    CHECK(degrees_between(body.orientation, before) < 0.001);
    CHECK(degrees_between(other.orientation, turned(10, 0, 20)) < 0.001);  // a body Kiln never tilted
    CHECK(h.turning.wraps == 1);
}

void test_attitude_input() {
    Tilted t;
    auto& h = t.h;
    const auto scaled = [](float length_squared) { return Quat{0, 0, 0, std::sqrt(length_squared)}; };
    uint32_t res = 99;
    for (const float fine : {1.0019f, 0.9981f})
        CHECK(h.tilt_order(t.a, scaled(fine), &res) == KILN_OK && res == KILN_FLIGHT_ACCEPTED);
    for (const float bad : {1.0021f, 0.9979f, 0.f, 2.f})
        CHECK(h.tilt_order(t.a, scaled(bad), &res) == KILN_ERR_INVALID_ARGUMENT);
    for (const Quat q : {Quat{NAN, 0, 0, 1}, Quat{0, INFINITY, 0, 1}, Quat{0, 0, 0, NAN}})
        CHECK(h.tilt_order(t.a, q, &res) == KILN_ERR_INVALID_ARGUMENT);
    // Without the flag the four numbers aren't read; a pivot goes only with an attitude, and no other flag exists.
    CHECK(h.tilt_order(t.a, {NAN, 0, 0, 1}, &res, {5, 0, 0}, 0) == KILN_OK && res == KILN_FLIGHT_ACCEPTED);
    for (const uint32_t flags : {2u, 4u, 5u})
        CHECK(h.tilt_order(t.a, Quat{}, &res, {5, 0, 0}, flags) == KILN_ERR_INVALID_ARGUMENT);
    // What is written has length 1.
    const Quat banked = turned(0, 0, 45);
    const float s = std::sqrt(1.0018f);
    CHECK(h.tilt(t.a, {banked.x * s, banked.y * s, banked.z * s, banked.w * s}) == KILN_FLIGHT_ACCEPTED);
    h.tick();
    const Quat q = t.body->orientation;
    CHECK(std::abs(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w - 1) < 1e-5f);
    CHECK(degrees_between(q, banked) < 0.01);
}

void test_attitude_levelled() {
    // Nose and roll go back by at most 90 degrees a second, 1.5 for each 1/60 s; the facing is the engine's.
    struct Case {
        double heading, nose, roll;
        uint32_t clocks;
        double per_step;
        int steps;
    };
    for (const Case c : {Case{100, 30, 45, 1, 1.5, 30}, Case{-50, -80, -75, 1, 1.5, 54}, Case{20, 0, 180, 1, 1.5, 120},
                         Case{100, 30, 45, 3, 4.5, 10}, Case{100, 80, -80, 60, 18, 5}}) {
        Tilted t;
        auto& h = t.h;
        auto& body = *t.body;
        CHECK(h.tilt(t.a, turned(c.heading, c.nose, c.roll)) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        // The engine turns the body on by 2 degrees a step, and says nothing of the tilt.
        double heading = c.heading;
        h.turning.engine = [&](FakeEntity& e) { e.orientation = turned(heading += 2, 0, 0); };
        double nose = std::abs(c.nose), roll = std::abs(c.roll);
        const int held = std::max<int>(1, 6 / c.clocks);  // 0.1 s, or one longer step
        int steps = 0;
        while ((nose > 0.01 || roll > 0.01) && steps < 140) {
            CHECK(h.fly(t.a, {5, 0, 0}) == KILN_FLIGHT_ACCEPTED);
            h.tick(1, c.clocks);
            const double by = ++steps > held ? c.per_step : 0;
            const double n = std::abs(nose_of(body.orientation)), r = std::abs(roll_of(body.orientation));
            CHECK(std::abs(nose - n - std::min(nose, by)) < 0.02);
            CHECK(std::abs(roll - r - std::min(roll, by)) < 0.02);
            CHECK(std::abs(std::remainder(heading_of(body.orientation) - heading, 360)) < 0.02);
            nose = n, roll = r;
        }
        CHECK(steps == held + c.steps);
        // Upright: forgotten. What tilts it now isn't Kiln's to undo.
        h.turning.engine = [](FakeEntity& e) { e.orientation = turned(0, 10, 15); };
        const auto marks = h.turning.marks;
        h.tick(3);
        CHECK(h.turning.marks == marks && degrees_between(body.orientation, turned(0, 10, 15)) < 0.001);
    }
    // With the nose straight down or up the facing is still known.
    for (const double nose : {90.0, -90.0}) {
        Tilted t;
        CHECK(t.h.tilt(t.a, turned(40, nose, 0)) == KILN_FLIGHT_ACCEPTED);
        t.h.tick();
        t.h.tick(6 + 2);
        CHECK(std::abs(std::abs(nose_of(t.body->orientation)) - 87) < 0.05);
        CHECK(std::abs(heading_of(t.body->orientation) - 40) < 0.05);
    }
    // The engine takes a nose back by 6 degrees for each 1/60 s and drops the roll. Kiln goes on from its own last angles.
    {
        Tilted t;
        auto& h = t.h;
        CHECK(h.tilt(t.a, turned(100, -21, 12)) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        h.turning.engine = [](FakeEntity& e) { e.orientation = turned(100, std::min(0.0, nose_of(e.orientation) + 6), 0); };
        for (int i = 1; i <= 20; ++i) {
            h.tick();
            const double back = 1.5 * std::max(0, i - 6);
            CHECK(degrees_between(t.body->orientation, turned(100, -std::max(0.0, 21 - back), std::max(0.0, 12 - back))) < 0.05);
        }
    }
}

// A body whose steering goes from one lease to another misses the orders of a step or two. It stays as it is meanwhile.
void test_attitude_held_between_orders() {
    const Quat lies = turned(40, 10, 10);
    Tilted t;
    auto& h = t.h;
    double heading = 40;
    h.turning.engine = [&](FakeEntity& e) { e.orientation = turned(heading, std::max(0.0, nose_of(e.orientation) - 6), 0); };
    for (const uint32_t clocks : {1u, 2u, 7u, 60u}) {
        CHECK(h.tilt(t.a, lies) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        h.tick(1, clocks);  // no order: one step of any length
        CHECK(degrees_between(t.body->orientation, lies) < 0.05);
        CHECK(h.tilt(t.a, lies) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        CHECK(degrees_between(t.body->orientation, lies) < 0.05);
    }
    // Each order starts the 0.1 s anew, and the facing is the engine's all the time.
    h.tick(5);
    CHECK(h.tilt(t.a, lies) == KILN_FLIGHT_ACCEPTED);
    h.tick();
    heading = 50;
    h.tick(6);
    CHECK(degrees_between(t.body->orientation, turned(50, 10, 10)) < 0.05);
    h.tick();
    CHECK(degrees_between(t.body->orientation, turned(50, 8.5, 8.5)) < 0.05);
}

// After `held` steps the roll left goes down by 1.5 degrees in each, to upright, and then nothing is written.
void check_rolls_back(Harness& h, const FakeEntity& body, double from, int held = 6) {
    for (double left = from; left > 0.01;) {
        if (held-- <= 0) left = std::max(0.0, left - 1.5);
        h.tick();
        CHECK(std::abs(std::abs(roll_of(body.orientation)) - left) < 0.02);
    }
    const auto marks = h.turning.marks;
    h.tick(3);
    CHECK(h.turning.marks == marks);
}

void test_attitude_levelled_after_the_end() {
    const Quat banked = turned(90, 0, 30);
    // The order ran out: it counts in the step it was given for.
    {
        Tilted t;
        CHECK(t.h.tilt(t.a, banked) == KILN_FLIGHT_ACCEPTED);
        t.h.tick();
        check_rolls_back(t.h, *t.body, 30);
    }
    // The lease has ended.
    {
        Tilted t;
        CHECK(t.h.tilt(t.a, banked) == KILN_FLIGHT_ACCEPTED);
        t.h.tick();
        CHECK(t.h.broker.release(kOwner, t.a.lease) == KILN_OK);
        check_rolls_back(t.h, *t.body, 30);
    }
    // The mod is gone.
    {
        Tilted t;
        CHECK(t.h.tilt(t.a, banked) == KILN_FLIGHT_ACCEPTED);
        t.h.tick();
        t.h.broker.owner_retiring(kOwner);
        check_rolls_back(t.h, *t.body, 30);
    }
    // Out of the air: falling, and on the ground.
    for (const bool stands : {false, true}) {
        Tilted t;
        CHECK(t.h.tilt(t.a, banked) == KILN_FLIGHT_ACCEPTED);
        t.h.tick();
        t.body->actor_flags = kReadyBit;
        if (stands) t.body->actor_flags |= kGroundedBit;
        check_rolls_back(t.h, *t.body, 30);
        const uint32_t phase = t.h.read(t.a).phase;
        CHECK(stands ? phase == KILN_FLIGHT_GROUNDED : phase == KILN_FLIGHT_FALLING);
    }
    // Flight itself is off (a velocity store lost): the body still comes back.
    {
        Tilted t;
        CHECK(t.h.tilt(t.a, banked) == KILN_FLIGHT_ACCEPTED);
        t.h.tick();
        const auto& tap = t.h.taps[fly::tap_activeVelocityStore::kTapIndex];
        CHECK(tap.disabled != nullptr);
        if (tap.disabled) tap.disabled(501, tap.user);
        check_rolls_back(t.h, *t.body, 30);
    }
}

void test_attitude_from_the_stop_event() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    auto& body = h.add_entity(3062);
    body.position = {0, 2, 0};
    body.velocity = {12, 0, 0};
    body.collider_ground_distance = 2;
    const auto a = h.authority_of(h.grant_lease(3062));
    const auto profile = h.momentum_profile(20, 8, 20, 24, 2, 90);
    KilnFlightState s{}; s.size = sizeof s;
    CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK);
    const Quat banked = turned(90, 0, 30);
    const auto step = [&](double roll) {
        CHECK(h.tilt(a, banked, {12, 0, 0}) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        h.invoke_store(false, 3062);
        h.invoke_store(true, 3062);
        CHECK(std::abs(std::abs(roll_of(body.orientation)) - roll) < 0.02);
    };
    for (int i = 0; i < 2; ++i) h.tick(), h.invoke_store(false, 3062), h.invoke_store(true, 3062);
    CHECK(h.land(a, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
    step(30);  // a landing at a run goes on under its orders, and they tilt
    body.position = {0, 0.5f, 0};
    body.collider_ground_distance = 0.5f;
    step(30);
    CHECK(h.stops() == 0);
    body.collider_ground_distance = 0.02f;
    body.action_active = true;  // the engine holds on to the flight for a while
    step(30);  // no order counts any more
    CHECK(h.stops() == 1);
    step(30);
    body.action_active = false;
    body.actor_flags = kReadyBit | kGroundedBit;
    h.tick();
    CHECK(std::abs(std::abs(roll_of(body.orientation)) - 30) < 0.02);
    check_rolls_back(h, body, 30, 3);
}

void test_attitude_only_in_the_air() {
    Harness h;
    CHECK(h.register_flight());
    auto& body = h.add_entity(3063);
    body.actor_flags = kReadyBit | kGroundedBit;
    body.position = {0, 0, 0};
    const auto a = h.authority_of(h.grant_lease(3063));
    const Quat banked = turned(0, 20, 30);
    uint32_t res = 99;
    CHECK(h.tilt_order(a, banked, &res) == KILN_OK && res == KILN_FLIGHT_NOT_STARTED);
    const auto profile = h.hover_profile();
    CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).phase == KILN_FLIGHT_TAKING_OFF);
    CHECK(h.tilt(a, banked) == KILN_FLIGHT_ACCEPTED);
    h.tick();
    body.action_active = true;
    h.tick(30);
    CHECK(h.turning.marks == 0 && degrees_between(body.orientation, Quat{}) < 0.001);
    body.actor_flags = kReadyBit | kFlyingBit;
    body.action_active = false;
    body.position.y = 3;
    h.tick();  // the order given on the way up counts in the first step in the air
    CHECK(degrees_between(body.orientation, banked) < 0.01);
}

void test_attitude_note_ends() {
    const Quat banked = turned(90, 0, 30);
    // With its incarnation, and with the body.
    for (const bool gone : {false, true}) {
        Tilted t;
        CHECK(t.h.tilt(t.a, banked) == KILN_FLIGHT_ACCEPTED);
        t.h.tick();
        if (gone) t.body->exists = false;
        else t.body->incarnation = 2;
        const auto marks = t.h.turning.marks;
        t.h.tick(3);
        t.body->exists = true;
        t.body->incarnation = 1;
        t.h.tick(3);
        CHECK(t.h.turning.marks == marks && degrees_between(t.body->orientation, banked) < 0.01);
    }
    // With the world: nothing is written into the next one, and it is wrapped anew when it is asked for.
    {
        Tilted t;
        auto& h = t.h;
        CHECK(h.tilt(t.a, banked) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        h.epoch = 2;
        h.broker.set_world(2, "next");
        const auto marks = h.turning.marks;
        h.tick(3);
        CHECK(h.turning.unwraps == 1 && h.turning.marks == marks);
        // Once the stage runs there for another body, a creature with the number of the old one is left as it is.
        h.add_entity(3065).position = {40, 5, 0};
        CHECK(h.tilt(flying(h, 3065, h.hover_profile()), banked) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        CHECK(h.turning.wraps == 2 && h.turning.marks == marks + 1 && degrees_between(t.body->orientation, banked) < 0.01);
        t.body->steering = true;  // the new world's creature: the old one's lease restored nothing
        const auto a = flying(h, 3060, h.hover_profile());
        CHECK(h.tilt(a, turned(0, 0, 50)) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        CHECK(h.turning.wraps == 2 && degrees_between(t.body->orientation, turned(0, 0, 50)) < 0.01);
    }
}

void test_attitude_off_alone() {
    const Quat banked = turned(90, 0, 30);
    const auto flies_level = [&](Tilted& t) {
        auto& h = t.h;
        CHECK(h.tilt(t.a, banked) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        CHECK(h.invoke_store(true, 3060).velocity.x == 5);
        CHECK(h.turning.wraps == 0 && h.turning.marks == 0 && degrees_between(t.body->orientation, Quat{}) < 0.001);
    };
    {
        Tilted t;
        t.h.turning.present = false;  // not there yet
        flies_level(t);
        t.h.turning.present = true;
        CHECK(t.h.tilt(t.a, banked) == KILN_FLIGHT_ACCEPTED);
        t.h.tick();
        CHECK(degrees_between(t.body->orientation, banked) < 0.01);
    }
    {
        Tilted t;
        t.h.turning.writes_transform = false;
        flies_level(t);
        t.h.turning.writes_transform = true;
        flies_level(t);  // decided for this world
    }
    {
        Tilted t(false);  // the layout of CurrentTransform isn't the one Kiln knows
        flies_level(t);
        for (const float n : t.h.read(t.a).attitude) CHECK(n == 0);
    }
}

void test_attitude_reading() {
    Tilted t;
    auto& h = t.h;
    auto& body = *t.body;
    body.orientation = turned(30, 10, -20);
    const auto is = [](const KilnFlightReading& r, const Quat& q) {
        return r.attitude[0] == q.x && r.attitude[1] == q.y && r.attitude[2] == q.z && r.attitude[3] == q.w;
    };
    CHECK(is(h.read(t.a), body.orientation));
    CHECK(is(h.read(t.a, kOther), Quat{0, 0, 0, 0}));
    body.has_transform = false;
    CHECK(is(h.read(t.a), Quat{0, 0, 0, 0}));
    // A lease without a flight reads it too.
    auto& walker = h.add_entity(3064);
    walker.actor_flags = kReadyBit | kGroundedBit;
    walker.orientation = turned(-70, 0, 5);
    CHECK(is(h.read(h.authority_of(h.grant_lease(3064))), walker.orientation));
}

// Where a point of the body, in its own axes from its feet, is in the world.
KilnVec3 point_of(const FakeEntity& body, const FlightVector& p) {
    const Quat& q = body.orientation;
    const Quat at = mul(mul(q, Quat{p.x, p.y, p.z, 0}), Quat{-q.x, -q.y, -q.z, q.w});
    return {body.position.x + at.x, body.position.y + at.y, body.position.z + at.z};
}
double apart(const KilnVec3& a, const KilnVec3& b) { return std::hypot(a.x - b.x, a.y - b.y, a.z - b.z); }

// One step of the server with this order: the engine turns the body, then moves it as Kiln's store says.
FlightVector turn_about(Tilted& t, const Quat& q, const FlightVector& point, const FlightVector& v, uint32_t clocks = 1) {
    uint32_t res = 99;
    CHECK(t.h.pivot_order(t.a, q, point, &res, v) == KILN_OK && res == KILN_FLIGHT_ACCEPTED);
    t.h.tick(1, clocks);
    const FlightVector given = t.h.invoke_store(true, 3060).velocity;
    const double dt = std::min(clocks / 60.0, 0.05);  // the longest the game moves a body in one step
    t.body->velocity = given;
    t.body->position = {t.body->position.x + given.x * dt, t.body->position.y + given.y * dt, t.body->position.z + given.z * dt};
    return given;
}

// The point named flies as ordered from the very first step, however the body turns round it, and no reading tells of the
// feet's swing.
void test_pivot_stays() {
    for (const uint32_t clocks : {1u, 3u, 6u}) for (const FlightVector point : {FlightVector{0, 1.4f, 0.3f}, FlightVector{-0.5f, 2, -1}}) {
        Tilted t;
        auto& h = t.h;
        auto& body = *t.body;
        body.orientation = turned(20, 0, 0);
        h.turning.engine = [](FakeEntity& e) { e.orientation = turned(heading_of(e.orientation), 0, 0); };  // as the engine does
        const FlightVector v{12, -3, 7};
        KilnVec3 want = point_of(body, point);
        const KilnVec3 feet = body.position;
        const double dt = std::min(clocks / 60.0, 0.05);
        double swing = 0;
        for (int i = 1; i <= 60; ++i) {
            const FlightVector given = turn_about(t, turned(20 + i, 5 * i, 9 * i), point, v, clocks);  // loops and rolls
            want = {want.x + v.x * dt, want.y + v.y * dt, want.z + v.z * dt};
            CHECK(apart(point_of(body, point), want) < 2e-3);
            swing = std::max(swing, apart(body.position, {feet.x + i * v.x * dt, feet.y + i * v.y * dt, feet.z + i * v.z * dt}));
            const auto r = h.read(t.a);
            for (int k = 0; k < 3; ++k) {
                const float ordered = k == 0 ? v.x : k == 1 ? v.y : v.z;
                CHECK(std::abs(r.velocity[k] - ordered) < 2e-3f && r.commanded[k] == ordered);
            }
            CHECK((r.flags & KILN_FLIGHT_READING_PIVOT) && r.pivot[0] == point.x && r.pivot[1] == point.y && r.pivot[2] == point.z);
            CHECK(std::hypot(given.x - v.x, given.y - v.y, given.z - v.z) > 1);
        }
        CHECK(swing > 2);  // so the feet did swing
        CHECK(degrees_between(body.orientation, turned(80, 300, 540)) < 0.01);
        // Turned already: nothing is added, and the next order without a point says so.
        const FlightVector still = turn_about(t, body.orientation, point, v, clocks);
        CHECK(std::hypot(still.x - v.x, still.y - v.y, still.z - v.z) < 1e-3);
        CHECK(h.tilt(t.a, body.orientation, v) == KILN_FLIGHT_ACCEPTED);
        const auto r = h.read(t.a);
        CHECK(!(r.flags & KILN_FLIGHT_READING_PIVOT) && r.pivot[0] == 0 && r.pivot[1] == 0 && r.pivot[2] == 0);
    }
    // The feet named as the point, or no point: the velocity goes on as it came.
    Tilted t;
    const FlightVector given = turn_about(t, turned(0, 40, 90), {0, 0, 0}, {5, 1, 0});
    CHECK(given.x == 5 && given.y == 1 && given.z == 0);
}

// Where the body can't be turned, its feet don't move round anything either.
void test_pivot_needs_the_turn() {
    const Quat banked = turned(90, 0, 30);
    const FlightVector point{0, 2, 0};
    const auto as_ordered = [&](Tilted& t) {
        for (int i = 0; i < 3; ++i) {
            const FlightVector given = turn_about(t, banked, point, {5, 0, 0});
            CHECK(given.x == 5 && given.y == 0 && given.z == 0);
        }
    };
    {
        Tilted t;
        t.h.turning.present = false;  // not there yet
        as_ordered(t);
        t.h.turning.present = true;
        const KilnVec3 was = point_of(*t.body, point);
        turn_about(t, banked, point, {0, 0, 0});
        CHECK(degrees_between(t.body->orientation, banked) < 0.01 && apart(point_of(*t.body, point), was) < 1e-3);
    }
    {
        Tilted t;
        t.h.turning.writes_transform = false;
        as_ordered(t);
    }
    {
        Tilted t(false);  // the layout of CurrentTransform isn't the one Kiln knows
        as_ordered(t);
    }
}

// At an obstacle and at the side of the world: what is left of the feet's way isn't told as the creature's speed.
void test_pivot_at_an_obstacle() {
    const FlightVector point{0, 2, 0};
    {
        Tilted t;
        auto& h = t.h;
        auto& body = *t.body;
        h.read(t.a);
        turn_about(t, turned(0, 0, 6), point, {0, 0, 30});
        body.collider_hit = true, body.collider_normal = {0, 0, -1};
        // The wall takes the way ahead and leaves the feet's swing to the side.
        const FlightVector given = turn_about(t, turned(0, 0, 12), point, {0, 0, 30});
        CHECK(std::abs(given.x) > 10 && std::abs(given.z - 30) < 1e-3);
        body.velocity = {given.x, given.y, 0.5f};
        CHECK(std::abs(h.read(t.a).velocity[0]) < 1e-2f);
        h.tick();
        auto r = h.read(t.a);
        CHECK(r.flags & KILN_FLIGHT_READING_CONTACT);
        CHECK(std::abs(r.contact.before[0]) < 1e-2f && std::abs(r.contact.before[1]) < 1e-2f && std::abs(r.contact.before[2] - 30) < 1e-2f);
        CHECK(std::abs(r.contact.after[0]) < 1e-2f && std::abs(r.contact.after[1]) < 1e-2f && std::abs(r.contact.after[2] - 0.5f) < 1e-2f);
        // One that stops the swing as well: no speed is made up from it.
        turn_about(t, turned(0, 0, 18), point, {0, 0, 30});
        body.velocity = {0, 0, 0};
        h.tick();
        r = h.read(t.a);
        for (int k = 0; k < 3; ++k) CHECK(std::abs(r.velocity[k]) < 1e-2f && std::abs(r.contact.after[k]) < 1e-2f);
    }
    // The feet stop at the line too.
    Tilted e;
    e.h.bounds_known = true;  // 0 to 1000 on x and z
    e.body->position = {998.999, 30, 500};
    const FlightVector out = turn_about(e, turned(0, 0, 90), point, {0, 0, 0});  // rolls: the feet swing along x
    e.body->position = {1.001, 30, 500};
    e.body->orientation = Quat{};
    const FlightVector back = turn_about(e, turned(0, 0, 90), point, {0, 0, 0});
    CHECK(std::max(std::abs(out.x), std::abs(back.x)) > 50 && std::min(std::abs(out.x), std::abs(back.x)) < 0.1f);
    for (int k = 0; k < 3; ++k) CHECK(e.h.read(e.a).commanded[k] == 0);
}

// A landing at a run: feet that a turn holds up are no ground under them.
void test_pivot_in_a_running_landing() {
    Tilted t;
    auto& h = t.h;
    auto& body = *t.body;
    body.position = {0, 2, 0};
    body.collider_ground_distance = 0.1f;  // near, not touching
    turn_about(t, Quat{}, {}, {12, -1, 0});
    CHECK(h.land(t.a, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
    const FlightVector behind{0, 0, -4};
    for (int i = 1; i <= 15; ++i) {
        // The nose goes up about a point behind the feet: they rise as fast as the order sinks, or faster.
        const FlightVector given = turn_about(t, turned(90, -1.5 * i, 0), behind, {12, -1, 0});
        CHECK(i < 2 || given.y > 0);
        CHECK(h.stops() == 0);
    }
}

void test_pivot_input() {
    Tilted t;
    uint32_t res = 99;
    const Quat q = turned(0, 0, 10);
    for (const FlightVector bad : {FlightVector{NAN, 0, 0}, FlightVector{0, INFINITY, 0}, FlightVector{0, 0, 16.01f}, FlightVector{0, -16.01f, 0}})
        CHECK(t.h.pivot_order(t.a, q, bad, &res) == KILN_ERR_INVALID_ARGUMENT && res == KILN_FLIGHT_NOT_READY);
    CHECK(t.h.pivot_order(t.a, q, {-16, 16, 16}, &res) == KILN_OK && res == KILN_FLIGHT_ACCEPTED);
    // Without its flag the point isn't read.
    CHECK(t.h.pivot_order(t.a, q, {NAN, 0, 0}, &res, {}, sizeof(KilnFlightVelocity), 1) == KILN_OK && res == KILN_FLIGHT_ACCEPTED);
}

}  // namespace

namespace {

// A creature that leaves the world sideways is deleted: a flying body stops 1 m before the side.
void test_world_edge() {
    {
        Harness h;
        CHECK(h.register_flight());
        h.bounds_known = true;  // 0 to 1000 on x and z
        auto& body = h.add_entity(3070);
        body.position = {500, 30, 500};
        const auto a = flying(h, 3070, h.hover_profile());
        const auto step = [&](const FlightVector& order) {
            CHECK(h.fly(a, order) == KILN_FLIGHT_ACCEPTED);
            h.tick(1, 3);  // 0.05 s, the longest the game moves a body in one step
            return h.invoke_store(true, 3070).velocity;
        };
        step({});
        for (const bool along_x : {true, false}) for (const float sign : {1.f, -1.f}) for (const double away : {30.0, 4.0, 1.0}) {
            body.position = {500, 30, 500};
            double& at = along_x ? body.position.x : body.position.z;
            at = sign > 0 ? 1000 - away : away;
            FlightVector order{7, 1, 7};
            (along_x ? order.x : order.z) = 90 * sign;
            for (int i = 0; i < 30; ++i) {
                const auto v = step(order);
                CHECK(v.y == 1 && (along_x ? v.z : v.x) == 7);  // only the speed towards the edge is cut
                body.position.x += v.x * 0.05, body.position.z += v.z * 0.05;
                CHECK(at >= 1 - 1e-4 && at <= 999 + 1e-4);
            }
            CHECK(std::abs(at - (sign > 0 ? 999 : 1)) < 1e-3);
        }
        // Past the line already: not pushed back, it only can't go farther out.
        body.position = {999.5, 30, 500};
        CHECK(step({90, 0, 0}).x == 0);
        CHECK(step({-90, 0, 0}).x == -90);
        const auto slide = step({0, 0, 20});
        CHECK(slide.x == 0 && slide.z == 20);
        CHECK(h.read(a).commanded[0] == 0);
        // A box that isn't known holds nothing back; set again, it counts from the next step.
        h.bounds_known = false;
        CHECK(step({90, 0, 0}).x == 90);
        h.bounds_known = true;
        CHECK(step({90, 0, 0}).x == 0);
        // The game deletes nothing above the top: a climbing body isn't held back there.
        for (const double y : {499.9, 520.0}) {
            body.position = {500, y, 500};
            const auto up = step({0, 30, 0});
            CHECK(up.x == 0 && up.y == 30 && up.z == 0);
        }
    }
    // The modes' own speed, too.
    for (const bool momentum : {false, true}) {
        Harness h;
        CHECK(h.register_flight());
        h.bounds_known = true;
        auto& body = h.add_entity(3071);
        body.position = {998.8, 30, 500};  // 0.2 m short of the line: less than the mode's own 6 m/s
        const auto a = armed(h, 3071, momentum);
        body.velocity = {20, 0, 0};
        CHECK(h.drive(a, {1, 0, 0}) == KILN_FLIGHT_ACCEPTED);
        h.tick(1, 3);
        CHECK(std::abs(h.invoke_store(true, 3071).velocity.x - 4) < 0.01f);
    }
    // And the speed Kiln keeps for a landing at a run without an order.
    {
        Harness h;
        CHECK(h.register_flight());
        h.tick();
        h.bounds_known = true;
        auto& body = h.add_entity(3072);
        body.position = {998.75, 2, 500};
        body.velocity = {12, 0, 0};
        body.collider_ground_distance = 2;
        const auto a = h.authority_of(h.grant_lease(3072));
        const auto profile = h.momentum_profile(20, 8, 20, 24, 2, 90);
        KilnFlightState s{}; s.size = sizeof s;
        CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK);
        for (int i = 0; i < 2; ++i) h.tick(), h.invoke_store(false, 3072), h.invoke_store(true, 3072);
        CHECK(h.land(a, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
        h.tick();
        const auto v = h.invoke_store(true, 3072).velocity;
        CHECK(std::abs(v.x - 5) < 0.01f && v.y == -3);
    }
    // The take-off at a run is flight's from the step of entry; ground orders are not flight's at all.
    {
        Harness h;
        CHECK(h.register_flight());
        h.bounds_known = true;
        auto& body = h.add_entity(3073);
        body.actor_flags = kReadyBit | kGroundedBit;
        body.position = {998.8, 0, 500};
        const auto lease = h.grant_lease(3073, KILN_CONTROL_ROLE_RIDDEN);
        with_ground_program(h);
        const auto a = h.authority_of(lease);
        auto command = gallop(lease);
        uint32_t result = KILN_GROUND_UNAVAILABLE;
        h.tick();
        CHECK(ground_submit(kOwner, &command, &result) == KILN_OK && result == KILN_GROUND_QUEUED);
        h.tick();
        CHECK(body.read_input_world_move().x == 1);
        body.velocity = {12, 0, 0};
        const auto profile = h.hover_profile();
        CHECK(h.take_off(a, KILN_TAKE_OFF_RUNNING, &profile).result == KILN_FLIGHT_ACCEPTED);
        CHECK(h.fly(a, {12, 4, 0}) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        body.actor_flags = kReadyBit | kFlyingBit;
        const auto wrote = h.invoke_store(true, 3073, {0, 0, 0});
        CHECK(std::abs(wrote.velocity.x - 4) < 0.01f && wrote.velocity.y == 4);
    }
}

// One server step in which both velocity stores ran, as they do for a body under Kiln.
void steered(Harness& h, KilnEntity id, int steps = 1) {
    for (int i = 0; i < steps; ++i) {
        h.tick();
        h.invoke_store(false, id);
        h.invoke_store(true, id);
    }
}

// The whole way of a creature nobody rides, as docs/kiln/services/creature-control.md shows it: from the ground up, along with a
// lean, down again and given back. Under a mod's own PetFollow lease, and under its Ridden lease above the one that Kiln.Pets
// holds on a pet: that one waits, and has the body again afterwards.
void test_flight_without_a_rider() {
    for (const bool pet : {false, true}) {
        Harness h;
        CHECK(h.register_flight());
        h.tick();
        constexpr KilnEntity id = 3299;
        auto& body = h.add_entity(id);
        body.actor_flags = kReadyBit | kGroundedBit;
        body.position = {0, 0, 0};
        body.collider_ground_distance = 0;
        KilnControlState pets{};
        if (pet) pets = h.grant_lease(id, KILN_CONTROL_ROLE_PET_FOLLOW, kOther);
        const auto lease = h.grant_lease(id, pet ? KILN_CONTROL_ROLE_RIDDEN : KILN_CONTROL_ROLE_PET_FOLLOW);
        const auto a = h.authority_of(lease);
        CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED && h.read(a).take_off == KILN_FLIGHT_ACCEPTED);
        if (pet) {
            // The pet's own lease flies nothing meanwhile.
            const auto theirs = h.authority_of(pets);
            CHECK(h.read(theirs, kOther).result == KILN_FLIGHT_NO_AUTHORITY);
            CHECK(h.fly(theirs, {1, 0, 0}, {1, 0, 0}, kOther) == KILN_FLIGHT_NO_AUTHORITY);
        }
        const auto up = h.take_off(a, KILN_TAKE_OFF_RUNNING);
        CHECK(up.result == KILN_FLIGHT_ACCEPTED && up.phase == KILN_FLIGHT_TAKING_OFF);
        CHECK(h.fly(a, {4, 6, 0}) == KILN_FLIGHT_ACCEPTED);
        steered(h, id);
        body.actor_flags = kReadyBit | kFlyingBit;
        body.position = {5, 8, 0};
        body.collider_ground_distance = 8;
        for (int i = 0; i < 8; ++i) {
            uint32_t res = 99;
            CHECK(h.pivot_order(a, turned(90, 0, 3 * i), {0, 1.4f, 0}, &res, {14, 0, 0}) == KILN_OK && res == KILN_FLIGHT_ACCEPTED);
            steered(h, id);
            CHECK(h.read(a).phase == KILN_FLIGHT_AIRBORNE && degrees_between(body.orientation, turned(90, 0, 3 * i)) < 0.01);
        }
        body.position = {30, 0.2, 0};
        body.collider_ground_distance = 0;
        steered(h, id, 8);
        CHECK(h.land(a).refusal == KILN_LANDING_OK);
        for (int i = 0; i < 10 && !h.stops(); ++i) steered(h, id);
        CHECK(h.stops() == 1);
        body.actor_flags = kReadyBit | kGroundedBit;
        h.tick();
        CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED);
        CHECK(h.broker.release(kOwner, a.lease) == KILN_OK);
        h.tick(8);
        CHECK(h.read(a).result == KILN_FLIGHT_NO_AUTHORITY);
        if (!pet) continue;
        KilnControlState back{};
        back.size = sizeof back;
        CHECK(h.broker.query(pets.lease, &back) == KILN_OK && back.lease_state == KILN_CONTROL_ACTIVE);
        CHECK(back.transition_sequence != pets.transition_sequence);
        CHECK(h.read(h.authority_of(back), kOther).phase == KILN_FLIGHT_GROUNDED);
    }
}

// From the stop event on the touchdown is the engine's: nothing breaks it off, and the answers say so.
void test_touchdown_belongs_to_the_engine() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    auto& body = h.add_entity(3300);
    body.position = {0, 0.2, 0};
    body.collider_ground_distance = 0;
    const auto a = flying(h, 3300, h.hover_profile());
    CHECK(h.check(a).refusal != KILN_LANDING_UNAVAILABLE);
    steered(h, 3300, 8);
    CHECK(h.land(a).refusal == KILN_LANDING_OK);
    for (int i = 0; i < 10 && !h.stops(); ++i) steered(h, 3300);
    CHECK(h.stops() == 1);
    // The event is on its way in this step, and one step later it was sent.
    for (int i = 0; i < 2; ++i) {
        const auto cancelled = h.cancel(a);
        CHECK(cancelled.phase == KILN_FLIGHT_LANDING && cancelled.result == KILN_FLIGHT_NOT_READY);
        const auto again = h.take_off(a, KILN_TAKE_OFF_LIFT);
        CHECK(again.phase == KILN_FLIGHT_LANDING && again.result == KILN_FLIGHT_NOT_READY);
        CHECK(h.read(a).phase == KILN_FLIGHT_LANDING);
        steered(h, 3300);
    }
    body.actor_flags = kReadyBit | kGroundedBit;
    h.tick();
    CHECK(h.inspect(a).phase == KILN_FLIGHT_GROUNDED && h.inspect(a).result == KILN_FLIGHT_ACCEPTED);
}

// A take-off during a landing means "fly on", whatever mode it names: the flight goes on in its own.
void test_take_off_breaks_a_landing_off() {
    for (const int style : {KILN_LAND_SETTLE, KILN_LAND_RUNNING}) {
        Harness h;
        CHECK(h.register_flight());
        h.tick();
        auto& body = h.add_entity(3301);
        body.position = {0, 5, 0};
        body.collider_ground_distance = 5;
        const auto a = flying(h, 3301, h.momentum_profile(9, 4, 20, 30));
        CHECK(h.check(a).refusal != KILN_LANDING_UNAVAILABLE);
        steered(h, 3301, 8);
        CHECK(h.land(a, style).refusal == KILN_LANDING_OK);
        steered(h, 3301);
        CHECK(h.read(a).phase == KILN_FLIGHT_LANDING);
        const auto on = h.take_off(a, KILN_TAKE_OFF_LIFT);  // hover, with the body's own limits
        CHECK(on.phase == KILN_FLIGHT_AIRBORNE && on.result == KILN_FLIGHT_ACCEPTED);
        const auto r = h.read(a);
        CHECK(r.phase == KILN_FLIGHT_AIRBORNE && r.result == KILN_FLIGHT_ACCEPTED && r.landing_broken == KILN_LANDING_PENDING);
        CHECK(r.mode == KILN_FLIGHT_MOMENTUM && r.profile.horizontal_mps == 9);
        // In the air another mode is still refused.
        CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT).result == KILN_FLIGHT_NOT_READY);
    }
}

// Without a profile the limits come from the creature's own run speed, whatever a mod's speed change makes of it then.
void test_default_limits_are_the_creatures_own_speed() {
    for (const float now : {0.0f, 0.3f, 27.0f}) {  // held, slowed, faster
        Harness h;
        CHECK(h.register_flight());
        h.tick();
        auto& body = h.add_entity(3400);
        body.actor_flags = kReadyBit | kGroundedBit;
        body.run_speed = now;
        body.own_run_speed = 9;
        const auto a = h.authority_of(h.grant_lease(3400));
        CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT).result == KILN_FLIGHT_ACCEPTED);
        CHECK(h.read(a).profile.horizontal_mps == 9);
        // The change ends while it is on its way: the flight has the limits it took.
        body.run_speed = 9;
        body.own_run_speed = 0;
        h.tick();
        CHECK(h.read(a).profile.horizontal_mps == 9);
    }
    // A speed nothing can tell the own one of: refused, as before.
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    auto& body = h.add_entity(3401);
    body.actor_flags = kReadyBit | kGroundedBit;
    body.run_speed = 0;
    CHECK(h.take_off(h.authority_of(h.grant_lease(3401)), KILN_TAKE_OFF_LIFT).result == KILN_FLIGHT_UNSUPPORTED_BODY);
}

// During a landing at a run the reading says what the orders get.
void test_running_landing_reading() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    auto& body = h.add_entity(3302);
    body.position = {0, 2, 0};
    body.velocity = {12, 0, 0};
    body.collider_ground_distance = 0.01f;
    const auto a = flying(h, 3302, h.momentum_profile(20, 8, 20, 24));
    steered(h, 3302, 2);
    CHECK(h.land(a, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
    CHECK(h.read(a).result == KILN_FLIGHT_ACCEPTED && h.fly(a, {12, -1, 0}) == KILN_FLIGHT_ACCEPTED);
    steered(h, 3302);
    CHECK(h.stops() == 1);
    CHECK(h.read(a).result == KILN_FLIGHT_ACCEPTED && h.fly(a, {12, -1, 0}) == KILN_FLIGHT_ACCEPTED);
    // The engine has taken the flight away and nothing is under the feet yet: no order reaches the body.
    body.actor_flags = kReadyBit;
    h.tick();
    const auto r = h.read(a);
    CHECK(r.phase == KILN_FLIGHT_LANDING && r.result == KILN_FLIGHT_NOT_READY);
    CHECK(h.fly(a, {12, -1, 0}) == KILN_FLIGHT_NOT_READY);
}

// ACCEPTED is 0: no call of 0.2.0-dev.33.28 leaves the caller's zero, or an old yes, behind an error.
void test_no_yes_behind_an_error() {
    Harness h;
    CHECK(h.register_flight());
    h.add_entity(3303);
    const auto a = h.authority_of(h.grant_lease(3303));
    KilnFlightState s{};
    s.size = sizeof s;
    KilnFlightTakeOff t{};
    t.size = sizeof t;
    t.style = 7;
    CHECK(flight_take_off(kOwner, &a, &t, &s) == KILN_ERR_INVALID_ARGUMENT && s.result == KILN_FLIGHT_NOT_READY);
    t.style = KILN_TAKE_OFF_LIFT;
    t.profile.mode = KILN_FLIGHT_MOMENTUM_DEFAULTS;
    s.result = KILN_FLIGHT_ACCEPTED;
    CHECK(flight_take_off(kOwner, &a, &t, &s) == KILN_ERR_INVALID_ARGUMENT && s.result == KILN_FLIGHT_NOT_READY);
    s.result = KILN_FLIGHT_ACCEPTED;
    CHECK(flight_take_off(kOwner, nullptr, &t, &s) == KILN_ERR_INVALID_ARGUMENT && s.result == KILN_FLIGHT_NOT_READY);
    s.result = KILN_FLIGHT_ACCEPTED;
    CHECK(flight_cancel_landing(kOwner, nullptr, &s) == KILN_ERR_INVALID_ARGUMENT && s.result == KILN_FLIGHT_NOT_READY);
    KilnFlightVelocity v{};
    v.size = sizeof v;
    v.authority = a;
    for (const float bad : {NAN, INFINITY}) {
        v.velocity_x = bad;
        uint32_t result = KILN_FLIGHT_ACCEPTED;
        CHECK(flight_submit_velocity(kOwner, &v, &result) == KILN_ERR_INVALID_ARGUMENT && result == KILN_FLIGHT_NOT_READY);
    }
    v.velocity_x = 0;
    v.flags = 16;  // a flag of a later Kiln
    uint32_t result = KILN_FLIGHT_ACCEPTED;
    CHECK(flight_submit_velocity(kOwner, &v, &result) == KILN_ERR_INVALID_ARGUMENT && result == KILN_FLIGHT_NOT_READY);
    // Too short for the result field: nothing is written past it.
    KilnFlightState cut{};
    cut.size = offsetof(KilnFlightState, result);
    cut.result = 77;
    CHECK(flight_take_off(kOwner, &a, &t, &cut) == KILN_ERR_INVALID_ARGUMENT && cut.result == 77);
}

// A take-off at a run ends by itself also when its event never reaches the engine.
void test_running_take_off_without_its_event() {
    Harness h;
    CHECK(h.register_flight());
    auto& body = h.add_entity(3304);
    body.actor_flags = kReadyBit | kGroundedBit;
    body.position = {0, 0, 0};
    body.velocity = {12, 0, 0};
    const auto a = h.authority_of(h.grant_lease(3304));
    h.fail_program_emit = true;
    const auto profile = h.hover_profile();
    CHECK(h.take_off(a, KILN_TAKE_OFF_RUNNING, &profile).phase == KILN_FLIGHT_TAKING_OFF);
    h.tick(10);
    CHECK(h.read(a).phase == KILN_FLIGHT_TAKING_OFF);
    h.tick();
    CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED && h.read(a).take_off == KILN_FLIGHT_ACCEPTED);
    h.fail_program_emit = false;
    CHECK(h.take_off(a, KILN_TAKE_OFF_RUNNING, &profile).result == KILN_FLIGHT_ACCEPTED);
    h.tick();
    CHECK(h.emitted.size() == 1);
}

// The engine flies a body whose flight is over: it isn't on the ground, and the next take-off or landing takes it over.
void test_over_but_in_the_air() {
    for (const bool timed_out : {true, false}) for (const bool lands : {true, false}) {
        Harness h;
        CHECK(h.register_flight());
        h.tick();
        auto& body = h.add_entity(3305);
        const auto profile = h.hover_profile();
        KilnFlightAuthority a{};
        if (timed_out) {
            // A lift that takes longer than its 10 s and flies then.
            body.actor_flags = kReadyBit | kGroundedBit;
            body.position = {0, 0, 0};
            body.collider_enabled = false;
            a = h.authority_of(h.grant_lease(3305));
            CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_ACCEPTED);
            h.tick(55, 12);
            body.collider_enabled = true;
        } else {
            a = flying(h, 3305, profile);
            CHECK(h.read(a).phase == KILN_FLIGHT_AIRBORNE);
            steered(h, 3305);
            body.actor_flags = kReadyBit;
            h.tick();
            body.actor_flags = kReadyBit | kGroundedBit;
            body.position = {0, 0, 0};
            h.tick();
        }
        const uint32_t was = timed_out ? KILN_FLIGHT_TIMED_OUT : KILN_FLIGHT_GROUNDED;
        CHECK(h.inspect(a).phase == was && h.read(a).phase == KILN_FLIGHT_GROUNDED);
        const auto answered = h.inspect(a).result;
        body.actor_flags = kReadyBit | kFlyingBit;
        body.position = {0, 5, 0};
        h.tick(8);
        auto r = h.read(a);
        CHECK(r.phase == KILN_FLIGHT_AIRBORNE && r.result == KILN_FLIGHT_NOT_STARTED && r.take_off == KILN_FLIGHT_ACCEPTED);
        CHECK(r.ground == KILN_FLIGHT_GROUND_FOUND && r.height == 5);
        CHECK(h.inspect(a).phase == was && h.inspect(a).result == answered);  // 33.x: as it always said
        CHECK(!flight_owns_body(3305));
        if (lands) {
            h.tick(8);
            CHECK(h.check(a).refusal == KILN_LANDING_OK);
            uint32_t refusal = h.land(a).refusal;  // the first call takes the body over
            CHECK(refusal == KILN_LANDING_PENDING);
            for (int i = 0; i < 12 && refusal == KILN_LANDING_PENDING; ++i) steered(h, 3305), refusal = h.land(a).refusal;
            CHECK(refusal == KILN_LANDING_OK && h.read(a).phase == KILN_FLIGHT_LANDING);
        } else {
            const auto s = h.take_off(a, KILN_TAKE_OFF_LIFT, &profile);
            CHECK(s.phase == KILN_FLIGHT_AIRBORNE && s.result == KILN_FLIGHT_ACCEPTED);
            steered(h, 3305, 2);
            CHECK(h.fly(a, {3, 0, 0}) == KILN_FLIGHT_ACCEPTED && h.read(a).result == KILN_FLIGHT_ACCEPTED);
        }
    }
}

// Knocked out of the air on the way down, then standing: the landing it broke off is no answer on the ground.
void test_knocked_down_while_landing() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    auto& body = h.add_entity(3306);
    body.position = {0, 5, 0};
    body.collider_ground_distance = 5;
    const auto a = flying(h, 3306, h.hover_profile());
    CHECK(h.check(a).refusal != KILN_LANDING_UNAVAILABLE);
    steered(h, 3306, 8);
    CHECK(h.land(a).refusal == KILN_LANDING_OK);
    steered(h, 3306);
    body.actor_flags = kReadyBit;
    h.tick();
    CHECK(h.read(a).phase == KILN_FLIGHT_FALLING && h.inspect(a).phase == KILN_FLIGHT_LOST_AUTHORITY);
    body.actor_flags = kReadyBit | kGroundedBit;
    body.position = {0, 0, 0};
    h.tick();
    const auto s = h.inspect(a);
    CHECK(s.phase == KILN_FLIGHT_GROUNDED && s.result == KILN_FLIGHT_ACCEPTED);
}

// A body in the water never stands: a flight that ends there is over as on the ground.
void test_water_ends_a_flight() {
    constexpr uint8_t kFalls = 2, kSwims = 9, kDives = 10;
    const auto touched = [](Harness& h, KilnEntity id) {  // a landing at a run whose stop event is out
        auto& body = h.add_entity(id);
        body.position = {0, 0.4f, 0};
        body.collider_ground_distance = 0;
        const auto a = flying(h, id, h.hover_profile());
        CHECK(h.land(a, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
        h.tick();
        CHECK(h.stops() == 1 && h.read(a).phase == KILN_FLIGHT_LANDING);
        body.actor_flags = kReadyBit;
        body.moves = kFalls;
        h.tick(3);
        CHECK(h.read(a).phase == KILN_FLIGHT_LANDING && flight_owns_body(id));
        return a;
    };
    // It touches down at a run and slides into deep water.
    for (const uint8_t water : {kSwims, kDives}) {
        Harness h;
        CHECK(h.register_flight());
        const auto a = touched(h, 3400);
        h.entities.at(3400).moves = water;
        h.tick();
        CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED && !flight_owns_body(3400));  // the ground drive has it again
        CHECK(h.fly(a, {1, 0, 0}) == KILN_FLIGHT_NOT_STARTED);
        CHECK(h.air.size() == 2 && h.air[1].in_air == 0);  // and it is no body in the air to a rider who gets off
        h.tick(60, 10);
        CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED);
    }
    // Knocked out of the air, it falls into water; a clip that still plays on it is waited for, as on the ground.
    {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3401);
        body.position = {0, 20, 0};
        const auto a = armed(h, 3401);
        CHECK(h.read(a).phase == KILN_FLIGHT_AIRBORNE);
        body.actor_flags = kReadyBit;
        body.moves = kFalls;
        body.action_active = true;
        h.tick(5);
        CHECK(h.read(a).phase == KILN_FLIGHT_FALLING && h.air.size() == 1);
        body.moves = kSwims;
        h.tick();
        CHECK(h.read(a).phase == KILN_FLIGHT_FALLING);
        body.action_active = false;
        h.tick();
        CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED && h.inspect(a).phase == KILN_FLIGHT_GROUNDED);
        CHECK(h.air.size() == 2 && h.air[1].in_air == 0);
    }
    // A landing on one place: pushed into the water after the stop, and knocked into it on the way down.
    for (const bool stopped : {true, false}) {
        Harness h;
        CHECK(h.register_flight());
        h.tick();
        auto& body = h.add_entity(3402);
        body.position = {0, stopped ? 0.2 : 5.0, 0};
        body.collider_ground_distance = stopped ? 0.0f : 5.0f;
        const auto a = flying(h, 3402, h.hover_profile());
        CHECK(h.check(a).refusal != KILN_LANDING_UNAVAILABLE);
        steered(h, 3402, 8);
        CHECK(h.land(a).refusal == KILN_LANDING_OK);
        steered(h, 3402, stopped ? 12 : 1);
        CHECK(h.stops() == (stopped ? 1u : 0u) && h.read(a).phase == KILN_FLIGHT_LANDING);
        body.actor_flags = kReadyBit;
        body.moves = kSwims;
        h.tick(stopped ? 1 : 2);
        CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED && !flight_owns_body(3402));
    }
    // A lift from the ground whose body slides into the water before the engine heard of it goes on from there.
    {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3403);
        body.actor_flags = kReadyBit | kGroundedBit;
        body.position = {0, 0, 0};
        const auto a = h.authority_of(h.grant_lease(3403));
        const auto profile = h.hover_profile();
        CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_ACCEPTED);
        body.actor_flags = kReadyBit;
        body.moves = kSwims;
        h.emitted.clear();
        h.tick();
        CHECK(h.emitted.size() == 1 && h.emitted[0].name == "StartFlyingEvent" && h.read(a).phase == KILN_FLIGHT_TAKING_OFF);
    }
    // Where the game's layout doesn't match, and for a flight of the older calls, water is a fall as before.
    {
        Harness h;
        CHECK(h.register_flight(true, true, true, true, true, true, true, false));
        const auto a = touched(h, 3404);
        h.entities.at(3404).moves = kSwims;
        h.tick(30, 10);
        CHECK(h.read(a).phase == KILN_FLIGHT_LANDING);
        h.tick(40, 10);
        CHECK(h.read(a).phase == KILN_FLIGHT_FALLING && h.air.size() == 1);
    }
    {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3405);
        body.position = {0, 20, 0};
        const auto a = armed(h, 3405);
        body.actor_flags = kReadyBit;
        body.moves = kSwims;
        h.tick(3);
        CHECK(h.inspect(a).phase == KILN_FLIGHT_LOST_AUTHORITY);
    }
}

// Out of deep water: a body that swims or dives takes off as one that stands, in both styles.
void test_take_off_out_of_the_water() {
    constexpr uint8_t kFalls = 2, kFlies = 3, kSwims = 9, kDives = 10;
    const auto afloat = [](Harness& h, KilnEntity id, uint8_t water) -> KilnFlightAuthority {
        auto& body = h.add_entity(id);
        body.actor_flags = kReadyBit;  // the water never raises the grounded flag
        body.moves = water;
        body.position = {0, -1.85, 0};
        body.velocity = {3, 0, 0};
        body.collider_ground_distance = 12;
        return h.authority_of(h.grant_lease(id, KILN_CONTROL_ROLE_RIDDEN));
    };
    for (const uint8_t water : {kSwims, kDives}) for (const uint32_t style : {KILN_TAKE_OFF_LIFT, KILN_TAKE_OFF_RUNNING}) {
        Harness h;
        CHECK(h.register_flight());
        h.tick();
        const auto a = afloat(h, 3410, water);
        auto& body = h.entities.at(3410);
        const auto profile = h.momentum_profile();
        CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED && h.read(a).take_off == KILN_FLIGHT_ACCEPTED);
        const auto s = h.take_off(a, style, &profile);
        CHECK(s.result == KILN_FLIGHT_ACCEPTED && s.phase == KILN_FLIGHT_TAKING_OFF);
        h.emitted.clear();
        CHECK(h.fly(a, {4, 9, 0}) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        CHECK(h.emitted.size() == 1 && h.emitted[0].target == 3410);
        CHECK(!h.emitted.empty() &&
              h.emitted[0].name == (style == KILN_TAKE_OFF_LIFT ? "StartFlyingEvent" : "EnterFlyingStateEvent"));
        if (style == KILN_TAKE_OFF_RUNNING) {  // the order counts in the very step that takes the body out of the water
            h.invoke_store(false, 3410);
            const auto up = h.invoke_store(true, 3410).velocity;
            CHECK(up.x == 4 && up.y == 9 && up.z == 0);
        }
        // The engine flies it from here on, however deep it still is.
        body.actor_flags = kReadyBit | kFlyingBit;
        body.moves = kFlies;
        CHECK(h.fly(a, {4, 9, 0}) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        CHECK(h.read(a).phase == KILN_FLIGHT_AIRBORNE && h.read(a).result == KILN_FLIGHT_ACCEPTED && h.stops() == 0);
        h.invoke_store(false, 3410);
        CHECK(h.invoke_store(true, 3410).velocity.y == 9);
        CHECK(h.air.size() == 1 && h.air[0].in_air == 1);
    }
    // An action that plays holds a lift back, as on the ground; the engine is asked again until it flies.
    {
        Harness h;
        CHECK(h.register_flight());
        const auto a = afloat(h, 3411, kSwims);
        auto& body = h.entities.at(3411);
        const auto profile = h.hover_profile();
        body.action_active = true;
        CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_ACCEPTED);
        h.emitted.clear();
        h.tick(5);
        CHECK(h.emitted.empty() && h.read(a).phase == KILN_FLIGHT_TAKING_OFF);
        body.action_active = false;
        h.tick(40);
        CHECK(h.emitted.size() > 1 && h.emitted[0].name == "StartFlyingEvent");
    }
    // A lift that never came off is over in the water too, and the next one starts there.
    {
        Harness h;
        CHECK(h.register_flight());
        const auto a = afloat(h, 3412, kSwims);
        const auto profile = h.hover_profile();
        CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_ACCEPTED);
        h.tick(55, 12);
        CHECK(h.inspect(a).phase == KILN_FLIGHT_TIMED_OUT);
        CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED && h.read(a).take_off == KILN_FLIGHT_ACCEPTED);
        const auto s = h.take_off(a, KILN_TAKE_OFF_RUNNING, &profile);
        CHECK(s.result == KILN_FLIGHT_ACCEPTED && s.phase == KILN_FLIGHT_TAKING_OFF);
    }
    // In a fall there is nothing to lift from; and the older call wants the ground, as it always did.
    {
        Harness h;
        CHECK(h.register_flight());
        const auto a = afloat(h, 3413, kFalls);
        const auto profile = h.hover_profile();
        CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_NOT_READY);
        h.entities.at(3413).moves = kSwims;
        KilnFlightState s{};
        s.size = sizeof s;
        CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK && s.result == KILN_FLIGHT_NOT_READY);
        CHECK(!flight_owns_body(3413));
        // Begun on the ground and pushed into the water, an older flight sends nothing either.
        auto& body = h.entities.at(3413);
        body.actor_flags = kReadyBit | kGroundedBit;
        body.moves = 0;
        CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
        body.actor_flags = kReadyBit;
        body.moves = kSwims;
        h.emitted.clear();
        h.tick(5);
        CHECK(h.emitted.empty() && h.inspect(a).phase == KILN_FLIGHT_TAKING_OFF);
    }
    // Where the game's layout doesn't match, Kiln can't see the water: only a take-off at a run starts there.
    {
        Harness h;
        CHECK(h.register_flight(true, true, true, true, true, true, true, false));
        const auto a = afloat(h, 3414, kSwims);
        const auto profile = h.hover_profile();
        CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_NOT_READY);
        CHECK(h.take_off(a, KILN_TAKE_OFF_RUNNING, &profile).result == KILN_FLIGHT_ACCEPTED);
    }
}

// LandingStyle.Drop: the flight is over where the body lies, on any slope, with no look at the place.
void test_drop() {
    constexpr uint8_t kFalls = 2, kSwims = 9;
    // A crash on a hillside of 50 degrees: the two other styles say no there, or what they need isn't known.
    const auto crashed = [](Harness& h, KilnEntity id) {
        h.tick();
        auto& body = h.add_entity(id);
        body.position = {0, 0.4f, 0};
        body.collider_ground_distance = 0;
        const auto a = flying(h, id, h.hover_profile(), KILN_CONTROL_ROLE_RIDDEN);
        CHECK(h.check(a).refusal == KILN_LANDING_PENDING);  // the first one to ask: it is looked at from the next step on
        steered(h, id, 8);
        h.emitted.clear();
        return a;
    };
    enum class After { Stands, Slides, Falls, Swims };
    for (const After after : {After::Stands, After::Slides, After::Falls, After::Swims}) {
        Harness h;
        CHECK(h.register_flight());
        const auto a = crashed(h, 3420);
        plane(h, 50, 0);
        h.tick(20);
        auto& body = h.entities.at(3420);
        if (after == After::Falls) body.position.y = 30, body.collider_ground_distance = 30;
        CHECK(h.check(a).refusal == KILN_LANDING_UNEVEN);
        CHECK(h.check(a, KILN_LAND_DROP).refusal == KILN_LANDING_OK);
        CHECK(h.check(a, KILN_LAND_DROP).flags == KILN_LANDING_CHECK_WATER_NOT_CHECKED);  // no place, and nobody looked
        CHECK(h.emitted.empty() && h.read(a).phase == KILN_FLIGHT_AIRBORNE);  // only asked
        CHECK(h.land(a, KILN_LAND_DROP).refusal == KILN_LANDING_OK);
        CHECK(h.read(a).phase == KILN_FLIGHT_LANDING);
        CHECK(h.land(a, KILN_LAND_DROP).refusal == KILN_LANDING_OK);  // twice in one step is once
        CHECK(h.fly(a, {0, 4, 0}) == KILN_FLIGHT_NOT_READY);  // the flight is over for orders
        h.tick();
        CHECK(h.emitted.size() == 1 && h.stops() == 1);  // at once, in the next step
        h.invoke_store(false, 3420);
        CHECK(h.invoke_store(true, 3420).velocity.y == 99);  // the engine has the body: no order writes over it
        CHECK(h.land(a, KILN_LAND_DROP).refusal == KILN_LANDING_NOT_FLYING);
        body.actor_flags = after == After::Stands ? kReadyBit | kGroundedBit : kReadyBit;
        body.moves = after == After::Swims ? kSwims : after == After::Stands ? 0 : kFalls;
        h.tick();
        const auto r = h.read(a);
        if (after == After::Stands || after == After::Swims) {
            CHECK(r.phase == KILN_FLIGHT_GROUNDED && r.take_off == KILN_FLIGHT_ACCEPTED);
            CHECK(h.inspect(a).phase == KILN_FLIGHT_GROUNDED && h.inspect(a).result == KILN_FLIGHT_ACCEPTED);
        } else {
            CHECK(r.phase == KILN_FLIGHT_FALLING);
            h.tick(400);  // however long it takes to come to rest
            CHECK(h.read(a).phase == KILN_FLIGHT_FALLING);
            body.actor_flags = kReadyBit | kGroundedBit;
            h.tick();
            CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED);
        }
        CHECK(!flight_owns_body(3420) && h.stops() == 1);
        CHECK(h.check(a, KILN_LAND_DROP).refusal == KILN_LANDING_NOT_FLYING);
        CHECK(h.land(a, KILN_LAND_DROP).refusal == KILN_LANDING_NOT_FLYING && h.stops() == 1);
    }
    // It takes over a landing of either style that runs.
    for (const int style : {KILN_LAND_SETTLE, KILN_LAND_RUNNING}) {
        Harness h;
        CHECK(h.register_flight());
        h.tick();
        auto& body = h.add_entity(3421);
        body.position = {0, 5, 0};
        body.collider_ground_distance = 5;
        const auto a = flying(h, 3421, h.hover_profile());
        CHECK(h.check(a).refusal != KILN_LANDING_UNAVAILABLE);
        steered(h, 3421, 8);
        CHECK(h.land(a, style).refusal == KILN_LANDING_OK);
        steered(h, 3421);
        CHECK(h.read(a).phase == KILN_FLIGHT_LANDING && h.stops() == 0);
        CHECK(h.check(a, KILN_LAND_DROP).refusal == KILN_LANDING_OK);
        CHECK(h.land(a, KILN_LAND_DROP).refusal == KILN_LANDING_OK);
        h.tick();
        CHECK(h.stops() == 1);
        body.actor_flags = kReadyBit;
        h.tick();
        CHECK(h.read(a).phase == KILN_FLIGHT_FALLING && h.read(a).landing_broken == KILN_LANDING_PENDING);
    }
    // Until the stop is out it can be taken back.
    {
        Harness h;
        CHECK(h.register_flight());
        const auto a = crashed(h, 3422);
        CHECK(h.land(a, KILN_LAND_DROP).refusal == KILN_LANDING_OK);
        CHECK(h.cancel(a).result == KILN_FLIGHT_ACCEPTED);
        h.tick(3);
        CHECK(h.stops() == 0 && h.read(a).phase == KILN_FLIGHT_AIRBORNE);
    }
    // The engine leaves flight when the running action is over, and may miss an event in a stagger: it is asked again.
    {
        Harness h;
        CHECK(h.register_flight());
        const auto a = crashed(h, 3423);
        auto& body = h.entities.at(3423);
        body.action_active = true;
        CHECK(h.land(a, KILN_LAND_DROP).refusal == KILN_LANDING_OK);
        h.tick(100, 12);  // 20 s
        CHECK(h.read(a).phase == KILN_FLIGHT_LANDING && h.stops() > 1 && h.stops() < 100);
        body.action_active = false;
        h.tick(3);
        CHECK(h.read(a).phase == KILN_FLIGHT_LANDING);
        body.actor_flags = kReadyBit | kGroundedBit;
        h.tick();
        CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED);
    }
    // A body the engine never lets go of flies on after 5 s, and says so.
    {
        Harness h;
        CHECK(h.register_flight());
        const auto a = crashed(h, 3424);
        CHECK(h.land(a, KILN_LAND_DROP).refusal == KILN_LANDING_OK);
        h.tick(24, 12);
        CHECK(h.read(a).phase == KILN_FLIGHT_LANDING);
        h.tick(3, 12);
        CHECK(h.read(a).phase == KILN_FLIGHT_AIRBORNE && h.read(a).landing_broken == KILN_LANDING_UNAVAILABLE);
        CHECK(h.fly(a, {1, 0, 0}) == KILN_FLIGHT_ACCEPTED);
    }
    // A body that isn't ready is held by the game: the answer waits. One the engine flies without a flight is taken over.
    {
        Harness h;
        CHECK(h.register_flight());
        const auto a = crashed(h, 3425);
        auto& body = h.entities.at(3425);
        body.actor_flags = kFlyingBit;
        h.tick();
        CHECK(h.check(a, KILN_LAND_DROP).refusal == KILN_LANDING_PENDING);
        CHECK(h.land(a, KILN_LAND_DROP).refusal == KILN_LANDING_PENDING && h.stops() == 0);
        body.actor_flags = kReadyBit | kFlyingBit;  // the ground is there
        CHECK(h.land(a, KILN_LAND_DROP).refusal == KILN_LANDING_OK);
        h.tick();
        CHECK(h.stops() == 1);
        h.emitted.clear();
        auto& other = h.add_entity(3426);
        other.actor_flags = kReadyBit | kFlyingBit;
        other.position = {40, 6, 0};
        const auto b = h.authority_of(h.grant_lease(3426));
        CHECK(h.check(b, KILN_LAND_DROP).refusal == KILN_LANDING_OK);
        CHECK(h.land(b, KILN_LAND_DROP).refusal == KILN_LANDING_OK);
        h.tick();
        CHECK(h.stops() == 1 && h.read(b).phase == KILN_FLIGHT_LANDING);
    }
    // The drop is the first call of 0.2.0-dev.33.28 about a flight. When its body stopped being ready, the rules it had until
    // then ended it, and the engine flies the body on: that is asked again until the ground is there, and never left up there.
    for (const bool acts : {false, true}) {
        Harness h;
        CHECK(h.register_flight());
        h.tick();
        auto& body = h.add_entity(3427);
        body.position = {0, 0.4f, 0};
        const auto a = flying(h, 3427, h.hover_profile(), KILN_CONTROL_ROLE_RIDDEN);
        steered(h, 3427, 4);
        h.emitted.clear();
        body.actor_flags = kFlyingBit;
        h.tick(3);
        CHECK(h.inspect(a).phase == KILN_FLIGHT_LOST_AUTHORITY);  // as 33.27 says it
        CHECK(h.check(a, KILN_LAND_DROP).refusal == KILN_LANDING_PENDING);
        CHECK(h.land(a, KILN_LAND_DROP).refusal == KILN_LANDING_PENDING && h.stops() == 0);
        CHECK(h.inspect(a).phase == KILN_FLIGHT_LOST_AUTHORITY);  // a no changes nothing
        body.actor_flags = kReadyBit | kFlyingBit;
        body.action_active = acts;
        CHECK(h.check(a, KILN_LAND_DROP).refusal == KILN_LANDING_OK);
        CHECK(h.land(a, KILN_LAND_DROP).refusal == KILN_LANDING_OK);
        h.tick();
        CHECK(h.stops() == 1 && h.read(a).phase == KILN_FLIGHT_LANDING);
        body.action_active = false;
        body.actor_flags = kReadyBit | kGroundedBit;
        h.tick();
        CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED && !flight_owns_body(3427));
    }
}

// The lines about a flight since the last call.
std::vector<std::string> flight_lines() {
    std::vector<std::string> out;
    for (const auto& line : g_log)
        if (line.starts_with("flight of ")) out.push_back(line);
    g_log.clear();
    return out;
}
bool says(const std::vector<std::string>& lines, size_t count, std::string_view what) {
    const bool ok = lines.size() == count && count && lines.back().find(what) != std::string::npos;
    if (!ok) {
        std::fprintf(stderr, "expected %zu line(s), the last with \"%.*s\"; got %zu\n", count, static_cast<int>(what.size()),
                     what.data(), lines.size());
        for (const auto& line : lines) std::fprintf(stderr, "  %s\n", line.c_str());
    }
    return ok;
}

// The terrain or the scene at the body isn't loaded for a moment: the game takes its ready flag away, holds it in its
// place, and gives the flag back by itself. The flight waits through that, and only a real loss ends it.
void test_flight_waits_for_a_body_that_is_not_ready() {
    constexpr uint64_t kAway = kFlyingBit, kBack = kReadyBit | kFlyingBit;
    for (const bool momentum : {false, true}) {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3400);
        body.position = {0, 30, 0};
        const auto a = flying(h, 3400, momentum ? h.momentum_profile() : h.hover_profile());
        steered(h, 3400, 8);
        CHECK(h.fly(a, {15, 0, 0}) == KILN_FLIGHT_ACCEPTED && h.read(a).result == KILN_FLIGHT_ACCEPTED);
        steered(h, 3400);
        flight_lines();
        body.actor_flags = kAway;
        body.velocity = {15, 0, 0};  // the engine leaves Velocity nonzero while ResolveActorCollider snaps CurrentTransform back
        h.ray_reason = "NotLoaded";
        for (int i = 0; i < 60 * 5; ++i) {  // longer than the seat's 2 s and than the reloads seen in the game
            steered(h, 3400);
            const auto r = h.read(a);
            const auto s = h.inspect(a);
            const bool waits = r.step == h.step && r.phase == KILN_FLIGHT_SUSPENDED && r.result == KILN_FLIGHT_NOT_READY &&
                               r.velocity[0] == 0 && r.velocity[1] == 0 && r.velocity[2] == 0 &&
                               r.commanded[0] == 0 && r.commanded[1] == 0 && r.commanded[2] == 0 &&
                               r.take_off == KILN_FLIGHT_NOT_READY && s.phase == KILN_FLIGHT_AIRBORNE &&
                               s.result == KILN_FLIGHT_ACCEPTED && flight_owns_body(3400);
            CHECK(waits);
            if (!waits) break;
            // DriveFlightVelocity keeps returning Accepted (preserving callers made before mod API 0.2.80) and stores the order.
            CHECK(h.fly(a, {15, 0, 0}) == KILN_FLIGHT_ACCEPTED);
            h.tick();
            CHECK(h.invoke_store(true, 3400).velocity.x == 15);
        }
        CHECK(h.drive(a, {0, 0, 0}) == KILN_FLIGHT_ACCEPTED);  // the seat's own order counts too
        // no landing begins from there
        CHECK(h.land(a).refusal == KILN_LANDING_PENDING && h.land(a, KILN_LAND_RUNNING).refusal == KILN_LANDING_PENDING);
        const KilnVec3 site{0, 0, 0};
        KilnFlightState s{};
        s.size = sizeof s;
        CHECK(flight_land(kOwner, &a, &site, &s) == KILN_OK && s.result == KILN_FLIGHT_NOT_READY);
        CHECK(h.read(a).phase == KILN_FLIGHT_SUSPENDED);
        CHECK(says(flight_lines(), 1, "not ready for gameplay"));
        body.actor_flags = kBack;
        h.ray_reason = nullptr;
        CHECK(h.fly(a, {15, 0, 0}) == KILN_FLIGHT_ACCEPTED);
        steered(h, 3400);
        CHECK(h.read(a).phase == KILN_FLIGHT_AIRBORNE && h.read(a).result == KILN_FLIGHT_ACCEPTED);
        CHECK(h.read(a).velocity[0] == 15);
        CHECK(h.invoke_store(true, 3400).velocity.x == 15);
        CHECK(says(flight_lines(), 1, "ready again"));
    }
}

// When MovementCollider.isWorldColliderReady drops (even before Actor.IsReadyForGameplay clears), ResolveActorCollider
// snaps CurrentTransform back to LastTransform every step: ReadFlight reports Suspended / NotReady with zero velocity,
// while DriveFlightVelocity keeps returning Accepted (so callers made before mod API 0.2.80 do not drop their flight/lease
// or flood logs) and InspectFlight stays on the stable Airborne phase.
void test_flight_suspended_when_world_collider_not_ready() {
    Harness h;
    CHECK(h.register_flight());
    auto& body = h.add_entity(3430);
    body.position = {0, 200, 0};
    body.velocity = {20, 0, 0};
    const auto a = flying(h, 3430, h.hover_profile());
    steered(h, 3430, 4);
    CHECK(h.fly(a, {20, 0, 0}) == KILN_FLIGHT_ACCEPTED);
    steered(h, 3430);
    CHECK(h.read(a).phase == KILN_FLIGHT_AIRBORNE && h.read(a).result == KILN_FLIGHT_ACCEPTED && h.read(a).velocity[0] == 20);

    // Server stops moving the body: isWorldColliderReady = false while Velocity still holds 20 m/s.
    flight_lines();
    body.collider_world_ready = false;
    // Simulate a caller made before mod API 0.2.80 that checks DriveFlightVelocity == Accepted every tick and
    // would abort/log on any other FlightResult.
    bool old_caller_dropped = false;
    int old_caller_errors = 0;
    auto old_caller_tick = [&](FlightVector vel) {
        if (h.fly(a, vel) != KILN_FLIGHT_ACCEPTED) {
            old_caller_dropped = true;
            ++old_caller_errors;
        }
    };
    old_caller_tick({20, 0, 0});
    CHECK(!old_caller_dropped && old_caller_errors == 0);
    auto r = h.read(a);
    CHECK(r.phase == KILN_FLIGHT_SUSPENDED && r.result == KILN_FLIGHT_NOT_READY &&
          r.velocity[0] == 0 && r.velocity[1] == 0 && r.velocity[2] == 0 &&
          r.commanded[0] == 0 && r.commanded[1] == 0 && r.commanded[2] == 0);
    for (int i = 0; i < 60 * 3; ++i) {
        old_caller_tick({18, 0, 0});
        steered(h, 3430);
    }
    CHECK(!old_caller_dropped && old_caller_errors == 0 && flight_owns_body(3430));
    CHECK(says(flight_lines(), 1, "not ready for gameplay"));  // single log line, no flood
    r = h.read(a);
    const auto s = h.inspect(a);
    CHECK(r.phase == KILN_FLIGHT_SUSPENDED && r.result == KILN_FLIGHT_NOT_READY &&
          r.velocity[0] == 0 && r.velocity[1] == 0 && r.velocity[2] == 0);
    CHECK(s.phase == KILN_FLIGHT_AIRBORNE && s.result == KILN_FLIGHT_ACCEPTED);  // 33.28 stable InspectFlight

    // Server moves the body again: resumes Airborne / Accepted with real velocity and keeps the newest order.
    body.collider_world_ready = true;
    body.velocity = {18, 0, 0};
    old_caller_tick({18, 0, 0});
    h.tick();
    CHECK(h.invoke_store(true, 3430).velocity.x == 18);
    r = h.read(a);
    CHECK(r.phase == KILN_FLIGHT_AIRBORNE && r.result == KILN_FLIGHT_ACCEPTED && r.velocity[0] == 18);
    CHECK(!old_caller_dropped && old_caller_errors == 0);

    // Also a body flying under the engine (no Kiln flight) reads Suspended and zero velocity when held still.
    auto& wild = h.add_entity(3431);
    wild.position = {0, 200, 0};
    wild.velocity = {12, 3, -4};
    wild.collider_world_ready = false;
    const auto wb = h.authority_of(h.grant_lease(3431));
    h.tick();
    const auto wr = h.read(wb);
    CHECK(wr.phase == KILN_FLIGHT_SUSPENDED && wr.result == KILN_FLIGHT_NOT_STARTED &&
          wr.velocity[0] == 0 && wr.velocity[1] == 0 && wr.velocity[2] == 0);

    // With its collider off (MovementCollider.isEnabled) the game's step leaves before it looks at the flag: the body
    // moves on, and its flight goes on.
    body.collider_world_ready = false;
    body.collider_enabled = false;
    CHECK(h.fly(a, {18, 0, 0}) == KILN_FLIGHT_ACCEPTED);
    h.tick();
    CHECK(h.read(a).phase == KILN_FLIGHT_AIRBORNE && h.read(a).result == KILN_FLIGHT_ACCEPTED && h.read(a).velocity[0] == 18);
}

// The collider alone counts only for a flight in the air that waits. The others go on as in 0.2.0-dev.33.36, which read the
// Actor's word alone: the game writes that one every 16 steps, so a collider without its world for a moment ended nothing.
void test_a_collider_without_its_world_ends_no_flight() {
    for (const bool followed : {false, true}) {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3432);
        body.position = {0, 200, 0};
        const auto a = armed(h, 3432);  // a flight of the older calls
        flight_lines();
        body.collider_world_ready = false;
        for (int i = 0; i < 15; ++i) {
            CHECK(h.drive(a, {1, 0, 0}) == KILN_FLIGHT_ACCEPTED);
            h.tick();
            CHECK(h.invoke_store(true, 3432).velocity.x > 0);
            if (!followed) continue;
            const auto r = h.look(a);  // the followers hear that the body is held, and that it goes nowhere
            CHECK(r.phase == KILN_FLIGHT_SUSPENDED && r.result == KILN_FLIGHT_NOT_READY);
            CHECK((r.flags & KILN_FLIGHT_READING_AHEAD) && r.ahead_seconds == 0 && r.ahead.x == body.position.x);
        }
        CHECK(h.inspect(a).phase == KILN_FLIGHT_AIRBORNE && h.inspect(a).result == KILN_FLIGHT_ACCEPTED);
        CHECK(flight_owns_body(3432) && flight_lines().empty());
        body.collider_world_ready = true;
        h.tick();
        CHECK(h.inspect(a).phase == KILN_FLIGHT_AIRBORNE);
        if (followed) CHECK(h.look(a).phase == KILN_FLIGHT_AIRBORNE);
        body.actor_flags = kFlyingBit;  // the Actor's word ends it, as it always has
        h.tick();
        CHECK(h.inspect(a).phase == KILN_FLIGHT_LOST_AUTHORITY);
    }
    // A take-off, old or new, begins and goes on.
    for (const bool older : {true, false}) {
        Harness h;
        CHECK(h.register_flight());
        h.tick();
        auto& body = h.add_entity(3433);
        body.actor_flags = kReadyBit | kGroundedBit;
        body.collider_world_ready = false;
        const auto a = h.authority_of(h.grant_lease(3433));
        const auto profile = h.hover_profile();
        KilnFlightState s{};
        s.size = sizeof s;
        if (older) CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
        else CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_ACCEPTED);
        h.tick(2);
        CHECK(!h.emitted.empty());
        CHECK(h.inspect(a).phase == KILN_FLIGHT_TAKING_OFF);
        if (!older) CHECK(h.read(a).phase == KILN_FLIGHT_TAKING_OFF && h.read(a).result == KILN_FLIGHT_ACCEPTED);
    }
}

// It doesn't wait for good, and a body that lost what a flight needs, or is gone, ends it at once.
void test_flight_ends_when_nobody_can_steer() {
    // dead: in the same step, also for a body that isn't ready
    for (const uint64_t dead : {kReadyBit | kFlyingBit | kDeadBit, kFlyingBit | kDeadBit}) {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3401);
        body.position = {0, 30, 0};
        const auto a = flying(h, 3401, h.hover_profile());
        CHECK(h.fly(a, {15, 0, 0}) == KILN_FLIGHT_ACCEPTED);
        steered(h, 3401, 3);
        flight_lines();
        body.actor_flags = dead;
        h.tick();
        CHECK(h.read(a).phase == KILN_FLIGHT_LOST_AUTHORITY && h.read(a).result == KILN_FLIGHT_NO_AUTHORITY);
        CHECK(h.fly(a, {1, 0, 0}) == KILN_FLIGHT_NO_AUTHORITY && !flight_owns_body(3401));
        h.tick(100);
        const auto lines = flight_lines();  // one line on the change, none per step
        CHECK(says(lines, 1, "dead") && lines[0].find("Airborne -> LostAuthority") != std::string::npos);
    }
    {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3410);
        body.position = {0, 30, 0};
        const auto a = flying(h, 3410, h.hover_profile());
        CHECK(h.fly(a, {15, 0, 0}) == KILN_FLIGHT_ACCEPTED);
        steered(h, 3410, 3);
        flight_lines();
        body.actor_flags = kFlyingBit;
        h.tick(60 * 29);
        CHECK(h.read(a).phase == KILN_FLIGHT_SUSPENDED && h.inspect(a).phase == KILN_FLIGHT_AIRBORNE);
        // ready for a step starts the time anew
        body.actor_flags = kReadyBit | kFlyingBit;
        h.tick();
        body.actor_flags = kFlyingBit;
        h.tick(60 * 29);
        CHECK(h.read(a).phase == KILN_FLIGHT_SUSPENDED && h.inspect(a).phase == KILN_FLIGHT_AIRBORNE);
        flight_lines();
        h.tick(60 * 2);
        CHECK(h.read(a).phase == KILN_FLIGHT_LOST_AUTHORITY && h.read(a).result == KILN_FLIGHT_NO_AUTHORITY);
        CHECK(says(flight_lines(), 1, "not ready for gameplay for 30 s"));
    }
    {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3411);
        body.position = {0, 30, 0};
        const auto a = flying(h, 3411, h.hover_profile());
        CHECK(h.fly(a, {15, 0, 0}) == KILN_FLIGHT_ACCEPTED);
        steered(h, 3411, 3);
        flight_lines();
        body.actor_flags = kFlyingBit;  // not ready, and then a component goes too: that is no wait
        h.tick();
        body.has_dynamic = false;
        h.tick();
        CHECK(h.read(a).phase == KILN_FLIGHT_LOST_AUTHORITY);
        CHECK(says(flight_lines(), 2, "component"));
    }
    {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3412);
        body.position = {0, 30, 0};
        const auto a = flying(h, 3412, h.hover_profile());
        CHECK(h.fly(a, {15, 0, 0}) == KILN_FLIGHT_ACCEPTED);
        steered(h, 3412, 3);
        flight_lines();
        body.exists = false;
        h.tick(5);
        CHECK(h.read(a).result == KILN_FLIGHT_NO_AUTHORITY && !flight_owns_body(3412));
        CHECK(says(flight_lines(), 1, "lease"));
    }
    // Knocked down: one line for the fall, none while it lasts, and it waits there as well.
    {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3413);
        body.position = {0, 30, 0};
        const auto a = flying(h, 3413, h.hover_profile());
        CHECK(h.fly(a, {15, 0, 0}) == KILN_FLIGHT_ACCEPTED);
        steered(h, 3413, 3);
        flight_lines();
        body.actor_flags = kReadyBit;
        h.tick(10);
        const auto lines = flight_lines();
        CHECK(says(lines, 1, "no longer flying") && lines[0].find("Airborne -> Falling") != std::string::npos);
        body.actor_flags = 0;
        h.tick(60);
        CHECK(h.read(a).phase == KILN_FLIGHT_FALLING);
        body.actor_flags = kReadyBit | kGroundedBit;
        h.tick();
        CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED);
    }
    // A take-off that never gets off the ground.
    {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3414);
        body.actor_flags = kReadyBit | kGroundedBit;
        body.collider_enabled = false;
        const auto a = h.authority_of(h.grant_lease(3414));
        const auto profile = h.hover_profile();
        CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_ACCEPTED);
        flight_lines();
        h.tick(55, 12);
        CHECK(h.inspect(a).phase == KILN_FLIGHT_TIMED_OUT);
        const auto lines = flight_lines();
        CHECK(says(lines, 1, "10 s") && lines[0].find("TakingOff -> TimedOut") != std::string::npos);
    }
    // A flight that never used a call of 33.28 ends at once, as in 33.27. Only the line is new.
    for (const bool followed : {false, true}) {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3415);
        body.position = {0, 20, 0};
        const auto a = armed(h, 3415);
        h.tick();
        if (followed) h.look(a);
        flight_lines();
        body.actor_flags = kFlyingBit;
        h.tick();
        if (followed) h.look(a);
        CHECK(h.inspect(a).phase == KILN_FLIGHT_LOST_AUTHORITY && h.inspect(a).result == KILN_FLIGHT_NO_AUTHORITY);
        CHECK(says(flight_lines(), 1, "not ready for gameplay"));
        body.actor_flags = kReadyBit | kFlyingBit;
        h.tick(5);
        CHECK(h.inspect(a).phase == KILN_FLIGHT_LOST_AUTHORITY && !flight_owns_body(3415));
    }
}

// A landing that is under way stands still meanwhile: none of its times runs out.
void test_landing_waits_for_a_body_that_is_not_ready() {
    {
        Harness h;
        CHECK(h.register_flight());
        h.tick();
        auto& body = h.add_entity(3420);
        body.position = {0, 5, 0};
        body.collider_ground_distance = 5;
        const auto a = flying(h, 3420, h.hover_profile());
        CHECK(h.check(a).refusal != KILN_LANDING_UNAVAILABLE);
        steered(h, 3420, 8);
        CHECK(h.land(a).refusal == KILN_LANDING_OK);
        steered(h, 3420);
        body.actor_flags = kFlyingBit;
        h.ray_reason = "NotLoaded";
        for (int i = 0; i < 60 * 6; ++i) steered(h, 3420);
        auto r = h.read(a);
        CHECK(r.phase == KILN_FLIGHT_SUSPENDED && r.result == KILN_FLIGHT_NOT_READY &&
              r.velocity[0] == 0 && r.velocity[1] == 0 && r.velocity[2] == 0 && h.stops() == 0);
        body.actor_flags = kReadyBit | kFlyingBit;
        h.ray_reason = nullptr;
        for (int i = 0; i < 30; ++i) steered(h, 3420);
        CHECK(h.read(a).phase == KILN_FLIGHT_LANDING);
        // the stop is out and the ground goes: it still ends on the ground, not as a time-out
        body.position = {0, 0.05, 0};
        body.collider_ground_distance = 0.01f;
        body.velocity = {};
        for (int i = 0; i < 10 && !h.stops(); ++i) steered(h, 3420);
        CHECK(h.stops() == 1);
        body.actor_flags = 0;
        h.tick(60 * 6);
        CHECK(h.read(a).phase == KILN_FLIGHT_SUSPENDED);
        body.actor_flags = kReadyBit | kGroundedBit;
        h.tick();
        CHECK(h.read(a).phase == KILN_FLIGHT_GROUNDED);
    }
    {
        Harness h;
        CHECK(h.register_flight());
        h.tick();
        auto& body = h.add_entity(3421);
        body.position = {0, 10, 0};
        body.velocity = {12, 0, 0};
        body.collider_ground_distance = 10;
        const auto a = flying(h, 3421, h.momentum_profile(20, 8, 20, 24, 2, 90));
        steered(h, 3421, 2);
        CHECK(h.land(a, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
        steered(h, 3421);
        body.actor_flags = kFlyingBit;
        h.ray_reason = "NotLoaded";
        for (int i = 0; i < 60 * 6; ++i) steered(h, 3421);
        CHECK(h.read(a).phase == KILN_FLIGHT_SUSPENDED && h.read(a).result == KILN_FLIGHT_NOT_READY &&
              h.read(a).velocity[0] == 0);
        CHECK(h.fly(a, {11, -2, 0}) == KILN_FLIGHT_ACCEPTED);
        h.tick();
        CHECK(h.invoke_store(true, 3421).velocity.x == 11);
        body.actor_flags = kReadyBit | kFlyingBit;
        h.ray_reason = nullptr;
        steered(h, 3421, 3);
        CHECK(h.read(a).phase == KILN_FLIGHT_LANDING && h.stops() == 0);
        CHECK(h.cancel(a).result == KILN_FLIGHT_ACCEPTED && h.read(a).phase == KILN_FLIGHT_AIRBORNE);
    }
}

// Many flyers share one volume answer a step: every one gets its landing answer, and every landing goes on.
void test_many_flyers_share_the_query() {
    constexpr int kFlyers = 10;
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    h.volume_quota = true;
    std::vector<KilnFlightAuthority> leases;
    for (int i = 0; i < kFlyers; ++i) {
        auto& body = h.add_entity(3320 + i);
        body.position = {i * 10.0, 5.0 + i, 0};
        body.collider_ground_distance = 5;
        leases.push_back(h.authority_of(h.grant_lease(3320 + i)));
    }
    const auto profile = h.hover_profile(6, 4, 20, 30);
    for (const auto& a : leases) CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_ACCEPTED);
    const auto all = [&](int steps) {
        for (int n = 0; n < steps; ++n) {
            h.tick();
            for (int i = 0; i < kFlyers; ++i) h.invoke_store(false, 3320 + i), h.invoke_store(true, 3320 + i);
        }
    };
    all(40);
    for (int n = 0; n < 40; ++n) {
        all(1);
        for (const auto& a : leases) CHECK(h.check(a).refusal == KILN_LANDING_OK);
    }
    for (const auto& a : leases) CHECK(h.land(a).refusal == KILN_LANDING_OK);
    all(240);
    for (const auto& a : leases) CHECK(h.read(a).phase == KILN_FLIGHT_LANDING);
}

// A mod whose queries are refused for its own budget doesn't take the turns of the others.
void test_a_refused_owner_holds_nobody_up() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    h.over_budget[kOther] = true;
    const auto profile = h.hover_profile();
    for (int i = 0; i < 4; ++i) {
        h.add_entity(3340 + i).position = {i * 10.0, 3, 0};
        const auto b = h.authority_of(h.grant_lease(3340 + i, KILN_CONTROL_ROLE_PET_FOLLOW, kOther));
        KilnFlightState s{}; s.size = sizeof s;
        CHECK(flight_start(kOther, &b, &profile, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
        CHECK(h.landing_call(b, false, -1, nullptr, kOther).refusal == KILN_LANDING_PENDING);
    }
    std::vector<KilnFlightAuthority> mine;
    for (int i = 0; i < 2; ++i) {
        h.add_entity(3350 + i).position = {i * 10.0, 20, 0};
        mine.push_back(h.authority_of(h.grant_lease(3350 + i)));
        CHECK(h.take_off(mine[i], KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_ACCEPTED);
    }
    h.tick(20);
    for (int n = 0; n < 40; ++n) {
        h.tick();
        for (const auto& a : mine) CHECK(h.check(a).refusal == KILN_LANDING_OK);
    }
}

// A flight started by the calls of 33.x that nobody asks for a landing answer costs none: no ray but the one straight
// down, no water, no volume.
void test_no_looks_for_an_older_flight() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    h.add_entity(3307).position = {0, 5, 0};
    const auto a = flying(h, 3307, h.hover_profile());
    steered(h, 3307, 30);
    CHECK(h.volume_calls == 0 && h.water_calls == 0);
    CHECK(h.check(a).refusal == KILN_LANDING_PENDING);
    steered(h, 3307, 2);
    CHECK(h.check(a).refusal == KILN_LANDING_OK && h.volume_calls == 1);
}

// While nobody flies, a server step of the flight service reads nothing of the game: no component, ray, bounds, water or
// volume, however many creatures mods hold.
void test_nobody_flies_reads_nothing() {
    Harness h;
    CHECK(h.register_flight());
    h.bounds_known = true;
    for (KilnEntity id = 3330; id < 3340; ++id) {
        auto& body = h.add_entity(id);
        body.actor_flags = kReadyBit | (id % 2 ? kGroundedBit : kFlyingBit);
        h.grant_lease(id, id % 3 ? KILN_CONTROL_ROLE_PET_FOLLOW : KILN_CONTROL_ROLE_RIDDEN);
    }
    h.tick(3);
    const auto steps = [&](int count) {
        const uint32_t before = h.game_reads + h.volume_calls + h.water_calls;
        for (int i = 0; i < count; ++i) {
            KilnTickInfo info{};
            info.size = sizeof info;
            info.world_kind = KILN_WORLD_SERVER;
            info.step = ++h.step;
            info.clock_delta = 1;
            flight_pre(h.epoch, h.broker_program_id, &info, h.sim_ns += kSecond / 60);
        }
        return h.game_reads + h.volume_calls + h.water_calls - before;
    };
    CHECK(steps(100) == 0);
    h.add_entity(3340).position = {500, 20, 500};
    flying(h, 3340, h.hover_profile());
    CHECK(steps(1) > 0);  // the count counts
}

// A mod that knows only the calls of 33.27 sees what it saw there, also while Kiln follows its flight in every step for
// another mod's phase event or for the gaits.
void test_older_calls_keep_their_rules(bool followed) {
    const auto follow = [followed](Harness& h, const KilnFlightAuthority& a, int steps = 1) {
        for (int i = 0; i < steps; ++i) {
            h.tick();
            if (followed) h.look(a);
        }
    };
    // Out of the air the flight is over, also when the body flies again or stands.
    for (const uint64_t later : {kFlyingBit, kGroundedBit}) {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3320);
        body.position = {0, 20, 0};
        const auto a = armed(h, 3320);
        follow(h, a);
        if (followed) CHECK(h.look(a).phase == KILN_FLIGHT_AIRBORNE);
        body.actor_flags = kReadyBit;
        follow(h, a);
        CHECK(h.inspect(a).phase == KILN_FLIGHT_LOST_AUTHORITY && !flight_owns_body(3320));
        body.actor_flags = kReadyBit | later;
        follow(h, a, 5);
        CHECK(h.inspect(a).phase == KILN_FLIGHT_LOST_AUTHORITY && !flight_owns_body(3320));
        CHECK(h.drive(a, {1, 0, 0}) != KILN_FLIGHT_ACCEPTED);
    }
    // The first step in the air stops the body; a take-off of 33.28 keeps the speed it has.
    for (const bool older : {true, false}) {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3321);
        body.position = {0, 5, 0};
        body.velocity = {5, 0, 0};
        const auto a = h.authority_of(h.grant_lease(3321));
        const auto profile = h.hover_profile();
        KilnFlightState s{}; s.size = sizeof s;
        if (older) CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
        else CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).result == KILN_FLIGHT_ACCEPTED);
        if (followed) h.look(a);
        follow(h, a);
        CHECK(h.invoke_store(false, 3321, {4, 5, 6}).velocity.x == (older ? 0 : 5));
    }
    // A take-off that timed out on the ground is not tried again under the same lease.
    {
        Harness h;
        CHECK(h.register_flight());
        auto& stuck = h.add_entity(3322);
        stuck.actor_flags = kReadyBit | kGroundedBit;
        stuck.collider_enabled = false;
        const auto a = h.authority_of(h.grant_lease(3322));
        const auto profile = h.hover_profile();
        KilnFlightState s{}; s.size = sizeof s;
        CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
        follow(h, a);
        h.tick(55, 12);
        CHECK(h.inspect(a).phase == KILN_FLIGHT_TIMED_OUT);
        if (followed) h.look(a);
        stuck.collider_enabled = true;
        CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK && s.phase == KILN_FLIGHT_TIMED_OUT);
        h.tick(3);
        CHECK(h.emitted.empty() && !flight_owns_body(3322));
    }
    // No landing answer is prepared for it: every mod shares the one volume query of a step.
    {
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3323);
        body.position = {0, 5, 0};
        const auto a = armed(h, 3323);
        for (int i = 0; i < 20; ++i) steered(h, 3323), follow(h, a, followed);
        CHECK(h.volume_calls == 0 && h.water_calls == 0);
        h.read(a);  // the mod's own reading asks for one
        steered(h, 3323, 8);
        CHECK(h.volume_calls != 0 && h.look(a).landing.refusal == KILN_LANDING_OK);
    }
    // Nor is a body the engine flies watched, or noted as in the air, because of a look.
    {
        Harness h;
        CHECK(h.register_flight());
        auto& stock = h.add_entity(3324);
        stock.position = {0, 20, 0};
        const auto a = h.authority_of(h.grant_lease(3324));
        follow(h, a, 5);
        if (followed) CHECK(h.look(a).phase == KILN_FLIGHT_AIRBORNE && h.look(a).result == KILN_FLIGHT_NOT_STARTED);
        CHECK(h.air.empty());
        h.read(a);
        h.tick();
        CHECK(h.air.size() == 1 && h.look(a).height > 0);
    }
}

// A LandFlight that never comes to the ground, by the answers of 0.2.0-dev.33.27: out of flight before the stop event the
// flight is over at once, after it the landing times out in 5 s. Neither answer changes with what the body does later.
void test_older_landing_keeps_its_answers(bool followed) {
    for (const bool stopped : {false, true}) {
        for (const uint64_t later : {kGroundedBit, kFlyingBit}) {
            Harness h;
            CHECK(h.register_flight());
            auto& body = h.add_entity(3325);
            body.position = {0, stopped ? 0.4 : 5.0, 0};
            body.velocity = {};
            const auto a = h.authority_of(h.grant_lease(3325));
            const auto profile = h.hover_profile();
            const auto pass = [&](int steps, uint32_t clock_delta) {
                for (int i = 0; i < steps; ++i) {
                    h.tick(1, clock_delta);
                    if (followed) h.look(a);
                }
            };
            KilnFlightState s{}; s.size = sizeof s;
            CHECK(flight_start(kOwner, &a, &profile, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
            pass(1, 1);
            h.invoke_store(false, 3325);
            pass(1, 1);
            h.invoke_store(true, 3325);
            const KilnVec3 site{0, 0, 0};
            CHECK(flight_land(kOwner, &a, &site, &s) == KILN_OK && s.result == KILN_FLIGHT_ACCEPTED);
            pass(1, 1);
            CHECK(h.emitted.size() == (stopped ? 1u : 0u));
            const auto over = [&] {
                const auto now = h.inspect(a);
                return now.phase == (stopped ? KILN_FLIGHT_TIMED_OUT : KILN_FLIGHT_LOST_AUTHORITY) &&
                       now.result == (stopped ? KILN_FLIGHT_LANDING_ABORTED : KILN_FLIGHT_NO_AUTHORITY) &&
                       h.drive(a, {1, 0, 0}) == (stopped ? KILN_FLIGHT_NOT_STARTED : KILN_FLIGHT_NO_AUTHORITY) &&
                       flight_start(kOwner, &a, &profile, &s) == KILN_OK && s.phase == now.phase && !flight_owns_body(3325);
            };
            body.actor_flags = kReadyBit;  // neither flying nor on the ground
            pass(1, 1);
            if (stopped) {
                CHECK(h.inspect(a).phase == KILN_FLIGHT_LANDING);
                pass(29, 10);
                CHECK(h.inspect(a).phase == KILN_FLIGHT_LANDING);
                pass(2, 10);
            }
            CHECK(over());
            body.actor_flags = kReadyBit | later;
            pass(5, 1);
            CHECK(over());
        }
    }
}

// One long server step alone breaks no landing off: it looks again before it gives up.
void test_landing_through_a_hiccup() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    auto& body = h.add_entity(3308);
    body.position = {0, 5, 0};
    body.collider_ground_distance = 5;
    const auto a = flying(h, 3308, h.hover_profile());
    CHECK(h.check(a).refusal != KILN_LANDING_UNAVAILABLE);
    steered(h, 3308, 8);
    CHECK(h.land(a).refusal == KILN_LANDING_OK);
    steered(h, 3308);
    h.ray_reason = "WorldNotReady";
    for (int i = 0; i < 6; ++i) h.tick(1, 12), h.invoke_store(true, 3308);
    CHECK(h.read(a).phase == KILN_FLIGHT_LANDING);
    h.ray_reason = nullptr;
    h.tick(1, 120);
    CHECK(h.read(a).phase == KILN_FLIGHT_LANDING);
    // Still nothing after 2 s: then it is broken off.
    h.ray_reason = "NotLoaded";
    for (int i = 0; i < 11; ++i) h.tick(1, 12), h.invoke_store(true, 3308);
    CHECK(h.read(a).phase == KILN_FLIGHT_AIRBORNE && h.read(a).landing_broken == KILN_LANDING_NOT_LOADED);
}

// Ordered down, a landing at a run goes on until the feet touch. Steps just above the ground count only while something
// carries the body: then contact never comes.
void test_running_goes_down_to_the_ground() {
    struct Run {
        Harness h;
        FakeEntity* body = nullptr;
        KilnFlightAuthority a{};
        double feet;
        Run(double feet) : feet(feet) {
            CHECK(h.register_flight());
            h.tick();
            body = &h.add_entity(3313);
            body->velocity = {12, 0, 0};
            put(2);
            a = flying(h, 3313, h.momentum_profile(20, 8, 20, 24));
            CHECK(h.land(a, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
            put(feet);
        }
        void put(double y) { body->position = {0, y, 0}, body->collider_ground_distance = static_cast<float>(y); }
        // One step of `clocks` at the order; the body comes down by `drop`.
        void step(double order, double drop, uint32_t clocks = 1) {
            CHECK(h.fly(a, {12, static_cast<float>(order), 0}) == KILN_FLIGHT_ACCEPTED);
            h.tick(1, clocks);
            put(feet -= drop);
        }
    };
    // Free, at 1 m/s down: 17 steps within 0.3 m, and the stop goes out at the ground.
    {
        Run r(0.299);
        while (r.feet > 0.02) {
            r.step(-1, 1 / 60.0);
            CHECK(r.h.stops() == 0);
        }
        r.step(-1, 0);
        CHECK(r.h.stops() == 1);
    }
    // Free at every length of a step, whether the game moved the body by the length Kiln was told before the step or by
    // the one it is told after it.
    for (const int after : {0, 1}) {
        Run r(0.299);
        constexpr std::array<uint32_t, 6> kClocks{1, 2, 1, 12, 3, 1};
        for (int i = 0; i < 60; ++i)
            r.step(-0.1, 0.1 * std::min(kClocks[(i + after) % 6] / 60.0, 0.05), kClocks[i % 6]);
        CHECK(r.feet > 0.02 && r.h.stops() == 0);
    }
    // Carried by uneven ground at 0.19 m: standing, or going down with the slope slower than it is ordered to.
    for (const double falls : {0.0, 6.9}) {
        Run r(0.19);
        for (int i = 1; i <= 11; ++i) {  // the first has none before it to compare with
            CHECK(r.h.stops() == 0);
            r.step(-9.9, 0);
            r.body->position.y = 0.19 - i * falls / 60;
        }
        CHECK(r.h.stops() == 1);
    }
    // Ordered to stay level or to climb: no stop, and after 5 s it flies on.
    for (const double order : {0.0, 0.5}) {
        Run r(0.19);
        for (int i = 0; i < 290; ++i) r.step(order, 0);
        CHECK(r.h.stops() == 0 && r.h.read(r.a).phase == KILN_FLIGHT_LANDING);
        for (int i = 0; i < 15; ++i) r.step(order, 0);
        CHECK(r.h.stops() == 0 && r.h.read(r.a).phase == KILN_FLIGHT_AIRBORNE);
        CHECK(r.h.read(r.a).landing_broken == KILN_LANDING_NO_GROUND);
    }
}

// The game moves a body by 0.05 s in one step, however long the step was: a landing at a run looks no farther ahead.
void test_running_looks_one_step_ahead() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    auto& body = h.add_entity(3309);
    body.position = {0, 2, 0};
    body.velocity = {20, 0, 0};
    body.collider_ground_distance = 2;
    h.floor_at = [](double x, double, double* y) { return *y = 0, x < 2; };
    const auto a = flying(h, 3309, h.momentum_profile(30, 8, 20, 24));
    CHECK(h.land(a, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
    h.tick(1, 12);
    CHECK(h.read(a).phase == KILN_FLIGHT_LANDING);
    body.position.x = 1.5;
    h.tick(1, 12);
    CHECK(h.read(a).phase == KILN_FLIGHT_AIRBORNE && h.read(a).landing_broken == KILN_LANDING_NO_GROUND);
}

// High up the long ray runs every sixth step; the height follows the body in between.
void test_height_between_long_rays() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    auto& body = h.add_entity(3310);
    body.position = {0, 100, 0};
    const auto a = flying(h, 3310, h.hover_profile(6, 30, 20, 200));
    for (int i = 0; i < 13; ++i) {
        body.position.y += 1.5;
        h.tick();
        const auto r = h.read(a);
        CHECK(r.ground == KILN_FLIGHT_GROUND_FOUND && std::abs(r.height - body.position.y) < 1e-3);
    }
}

// A wide body: what one corner may be off is still what it climbs, not its half width.
void test_landing_wide_body() {
    Harness h;
    CHECK(h.register_flight());
    h.tick();
    auto& body = h.add_entity(3311);
    body.position = {0, 12, 0};
    body.collider_width = 6;
    body.collider_height = 5;
    body.step_voxels = 1;
    const auto a = flying(h, 3311, h.hover_profile());
    h.check(a);
    const auto looked = [&] {
        h.tick(6);
        return h.check(a).refusal;
    };
    const auto corner = [&](double height) {
        h.floor_at = [=](double x, double z, double* y) { return *y = x > 2 && z > 2 ? height : 0, true; };
        return looked();
    };
    CHECK(corner(0.9) == KILN_LANDING_OK && corner(-0.9) == KILN_LANDING_OK);
    CHECK(corner(3) == KILN_LANDING_UNEVEN && corner(-3) == KILN_LANDING_UNEVEN);
    for (const double degrees : {10.0, 25.0, 44.0}) for (int eighth = 0; eighth < 8; ++eighth) {
        plane(h, degrees, eighth);
        CHECK(looked() == KILN_LANDING_OK);
    }
}

// A landing place out where the edge rule stops the body is out of reach, and says so at once.
void test_landing_site_past_the_edge() {
    Harness h;
    CHECK(h.register_flight());
    h.bounds_known = true;  // 0 to 1000 on x and z
    h.tick();
    auto& body = h.add_entity(3312);
    body.position = {998, 5, 500};
    const auto a = flying(h, 3312, h.hover_profile());
    const KilnVec3 past{999.6, 0, 500}, inside{998.9, 0, 500};
    CHECK(h.check(a, KILN_LAND_SETTLE, &past).refusal == KILN_LANDING_TOO_FAR);
    CHECK(h.check(a, KILN_LAND_SETTLE, &inside).refusal == KILN_LANDING_PENDING);
    steered(h, 3312, 8);
    CHECK(h.check(a, KILN_LAND_SETTLE, &inside).refusal == KILN_LANDING_OK);
    KilnFlightState s{};
    s.size = sizeof s;
    CHECK(flight_land(kOwner, &a, &past, &s) == KILN_OK && s.result == KILN_FLIGHT_LANDING_ABORTED);
    // Out there already, it may land where it is.
    body.position = {999.6, 5, 500};
    steered(h, 3312, 8);
    CHECK(h.check(a).refusal == KILN_LANDING_OK && h.land(a).refusal == KILN_LANDING_OK);
}

// A flight's own collision body: what the step of a flying creature is given, from the take-off to the end.
void test_flight_body() {
    const KilnFlightBody body{{0, 1.5f, 0}, {0, 2.5f, 0}, 0.5f, 0};
    const auto stock = [](Harness& h, KilnEntity e) { return h.sweep(e).stock; };
    const auto given = [](const Harness::Swept& s) {
        return !s.stock && std::abs(s.radius - 0.5f) < 1e-5f && std::abs(s.axis - 1) < 1e-5f;
    };
    Harness h;
    h.feature_body = true;
    CHECK(h.register_flight());
    h.floor_y = -100;
    auto& horse = h.add_entity(3000);
    horse.actor_flags = kReadyBit | kGroundedBit;
    horse.position = {0, -100, 0};
    horse.collider_ground_distance = 0;
    const auto a = h.authority_of(h.grant_lease(3000));
    CHECK(g_last_body_cap == KILN_CAP_REASON_NONE && h.step_hooks.empty());
    CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, nullptr, KILN_FLIGHT_HOVER, &body).result == KILN_FLIGHT_ACCEPTED);
    h.tick();
    CHECK(h.step_hooks.size() == 3);  // the step's entry and return, the shape's place; nobody reads its hits
    CHECK(stock(h, 3000));            // it still stands
    auto r = h.look(a);
    CHECK((r.flags & KILN_FLIGHT_READING_BODY) && r.body.radius == 0.5f && r.body.to[1] == 2.5f);

    // The engine takes it off within the step: the body counts at once, and turns with an order's attitude.
    horse.actor_flags = kReadyBit | kFlyingBit;
    horse.position = {0, 10, 0};
    CHECK(given(h.sweep(3000)));
    h.tick();
    h.invoke_store(true, 3000), h.invoke_store(false, 3000);
    h.tick();
    const Quat dive = turned(40, 50, 20);
    CHECK(h.tilt(a, dive) == KILN_FLIGHT_ACCEPTED);
    h.tick();
    auto s = h.sweep(3000);
    CHECK(given(s) && degrees_between(s.rotation, dive) < 0.01);
    h.tick();  // no order: as the creature is turned
    s = h.sweep(3000);
    CHECK(given(s) && degrees_between(s.rotation, dive) < 0.01);

    // A take-off over a flight in force changes nothing, also not its body.
    const KilnFlightBody other{{0, 1, 0}, {0, 2, 0}, 0.7f, 0};
    h.take_off(a, KILN_TAKE_OFF_LIFT, nullptr, KILN_FLIGHT_HOVER, &other);
    h.tick();
    CHECK(given(h.sweep(3000)) && h.read(a).body.radius == 0.5f);

    // Knocked out of the air it has its usual shape, and so it has once the lease is gone.
    horse.actor_flags = kReadyBit;
    h.tick();
    CHECK(stock(h, 3000));
    horse.actor_flags = kReadyBit | kFlyingBit;
    h.tick(2);
    CHECK(given(h.sweep(3000)));
    CHECK(h.broker.release(kOwner, a.lease) == KILN_OK);
    h.tick(2);
    CHECK(stock(h, 3000));
}

// Where the places are missing a flight goes on without its body, and says so.
void test_flight_body_missing() {
    const KilnFlightBody body{{0, 1.5f, 0}, {0, 2.5f, 0}, 0.5f, 0};
    for (int i = 0; i < 2; ++i) {
        Harness h;
        h.feature_body = i == 1;
        CHECK(h.register_flight(true, true, true, true, true, i == 0));
        h.add_entity(3001);
        const auto a = h.authority_of(h.grant_lease(3001));
        CHECK(g_last_body_cap == KILN_CAP_REASON_SYMBOL_MISSING && g_last_flight_cap == KILN_CAP_REASON_NONE);
        CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, nullptr, KILN_FLIGHT_HOVER, &body).result == KILN_FLIGHT_ACCEPTED);
        h.tick();
        const auto r = h.read(a);
        CHECK(r.phase == KILN_FLIGHT_AIRBORNE && !(r.flags & KILN_FLIGHT_READING_BODY) && r.body.radius == 0);
        CHECK(h.step_hooks.empty() && h.sweep(3001).stock);
    }
}

// The last contact: from the first read on, until the next take-off, also for a body the engine flies on its own.
void test_flight_contact() {
    Harness h;
    CHECK(h.register_flight());
    auto& horse = h.add_entity(3002);
    horse.velocity = {0, 0, 20};
    const auto a = h.authority_of(h.grant_lease(3002));
    CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT).result == KILN_FLIGHT_ACCEPTED);
    h.tick();
    const auto hit = [&](FlightVector normal) { horse.collider_hit = true, horse.collider_normal = normal; };
    hit({0, 0, -1});
    h.tick(2);
    CHECK(!(h.look(a).flags & KILN_FLIGHT_READING_CONTACT));  // nobody has read it yet, and a look isn't a read
    h.tick(2);
    CHECK(!(h.read(a).flags & KILN_FLIGHT_READING_CONTACT));
    h.tick(2);
    auto r = h.read(a);
    CHECK((r.flags & KILN_FLIGHT_READING_CONTACT) && r.contact.step == h.step - 1 && r.contact.normal[2] == -1);
    CHECK(r.contact.kind == KILN_FLIGHT_CONTACT_UNKNOWN && r.contact.entity == 0 && r.contact.flags == 0);

    // The speed it came with is the one Kiln gave the engine, the one after what the game left.
    CHECK(h.fly(a, {0, 0, 30}) == KILN_FLIGHT_ACCEPTED);
    h.tick();
    h.invoke_store(true, 3002);
    horse.velocity = {0, 0, 0.5f};
    h.tick();
    r = h.read(a);
    CHECK(r.contact.before[2] == 30 && r.contact.after[2] == 0.5f && r.contact.step == h.step - 1);
    const uint64_t last = r.contact.step;
    horse.collider_hit = false;
    h.tick(5);
    CHECK(h.read(a).contact.step == last);

    // On the ground it is still there; the next take-off starts anew.
    horse.actor_flags = kReadyBit | kGroundedBit;
    h.tick(2);
    CHECK(h.read(a).contact.step == last);
    CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT).result == KILN_FLIGHT_ACCEPTED);
    h.tick();
    CHECK(!(h.read(a).flags & KILN_FLIGHT_READING_CONTACT));

    // A body the engine flies without a take-off of Kiln's.
    auto& wild = h.add_entity(3003);
    const auto b = h.authority_of(h.grant_lease(3003));
    CHECK(h.read(b).result == KILN_FLIGHT_NOT_STARTED);
    h.tick();
    wild.collider_hit = true, wild.collider_normal = {0, 3, 0};
    h.tick();
    r = h.read(b);
    CHECK((r.flags & KILN_FLIGHT_READING_CONTACT) && r.contact.normal[1] == 1);

}

// Without the layout of the step's result nothing is said about a contact.
void test_flight_contact_missing() {
    Harness blind;
    CHECK(blind.register_flight(true, true, true, true, true, true, false));
    auto& bird = blind.add_entity(3004);
    const auto c = blind.authority_of(blind.grant_lease(3004));
    CHECK(blind.read(c).result == KILN_FLIGHT_NOT_STARTED);
    bird.collider_hit = true, bird.collider_normal = {0, 1, 0};
    blind.tick(3);
    CHECK(!(blind.read(c).flags & KILN_FLIGHT_READING_CONTACT));
}

// Callers built before the body and the contact have shorter structs: they keep working, and nothing is written past them.
void test_flight_struct_sizes() {
    Harness h;
    h.feature_body = true;
    CHECK(h.register_flight());
    auto& horse = h.add_entity(3005);
    const auto a = h.authority_of(h.grant_lease(3005));
    constexpr uint32_t old_take_off = offsetof(KilnFlightTakeOff, body), old_reading = offsetof(KilnFlightReading, body);
    static_assert(old_take_off == 48 && old_reading == 176);
    const auto start = [&](uint32_t size, uint32_t flags, const KilnFlightBody& body = {}) {
        KilnFlightTakeOff t{};
        t.size = size, t.flags = flags, t.body = body;
        t.profile.size = sizeof t.profile;
        KilnFlightState s{};
        s.size = sizeof s;
        return flight_take_off(kOwner, &a, &t, &s);
    };
    const KilnFlightBody body{{0, 1.5f, 0}, {0, 2.5f, 0}, 0.5f, 0};
    CHECK(start(old_take_off - 1, 0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(start(old_take_off, KILN_TAKE_OFF_BODY, body) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(start(sizeof(KilnFlightTakeOff), KILN_TAKE_OFF_BODY) == KILN_ERR_INVALID_ARGUMENT);  // no radius
    CHECK(start(sizeof(KilnFlightTakeOff), 1u << 2, body) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(start(old_take_off, 0, {{NAN, 0, 0}, {}, -1, 9}) == KILN_OK);  // past its size nothing is read
    h.tick();
    CHECK(!(h.read(a).flags & KILN_FLIGHT_READING_BODY));
    h.read(a);
    horse.collider_hit = true, horse.collider_normal = {0, 1, 0};
    h.tick(2);
    KilnFlightReading r;
    std::memset(&r, 0xab, sizeof r);
    r.size = old_reading, r.flags = 0;
    CHECK(flight_read(kOwner, &a, &r) == KILN_OK && r.size == old_reading && r.phase == KILN_FLIGHT_AIRBORNE);
    CHECK(!(r.flags & (KILN_FLIGHT_READING_BODY | KILN_FLIGHT_READING_CONTACT)));
    const auto* bytes = reinterpret_cast<const uint8_t*>(&r);
    CHECK(std::all_of(bytes + old_reading, bytes + sizeof r, [](uint8_t b) { return b == 0xab; }));
    r.size = old_reading - 1;
    CHECK(flight_read(kOwner, &a, &r) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(h.read(a).flags & KILN_FLIGHT_READING_CONTACT);

    // The same for those built before a turn had a point.
    constexpr uint32_t old_velocity = offsetof(KilnFlightVelocity, pivot), contact_reading = offsetof(KilnFlightReading, pivot);
    static_assert(old_velocity == 88 && contact_reading == 288);
    uint32_t res = 99;
    CHECK(h.pivot_order(a, Quat{}, {NAN, 0, 0}, &res, {}, old_velocity, 1) == KILN_OK && res == KILN_FLIGHT_ACCEPTED);
    CHECK(h.pivot_order(a, Quat{}, {0, 1, 0}, &res, {}, old_velocity, 3) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(h.pivot_order(a, Quat{}, {}, &res, {}, old_velocity - 1, 1) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(h.pivot_order(a, Quat{}, {0, 1, 0}, &res) == KILN_OK && res == KILN_FLIGHT_ACCEPTED);
    std::memset(&r, 0xab, sizeof r);
    r.size = contact_reading, r.flags = 0;
    CHECK(flight_read(kOwner, &a, &r) == KILN_OK && r.size == contact_reading);
    CHECK((r.flags & KILN_FLIGHT_READING_CONTACT) && !(r.flags & KILN_FLIGHT_READING_PIVOT));
    CHECK(std::all_of(bytes + contact_reading, bytes + sizeof r, [](uint8_t b) { return b == 0xab; }));
    CHECK(h.read(a).flags & KILN_FLIGHT_READING_PIVOT);
}

// The engine's own movement of a body in one step (docs/re/flight-body.md): whole clocks of 16,666,667 ns, three at most,
// a way of 0.5 mm or less on every axis is none, and the rest is cut to its 32.32 fixed point.
void engine_moves(FakeEntity& body, const FlightVector& v, uint32_t clocks) {
    const float dt = static_cast<float>(std::min(clocks, 3u) * 16'666'667e-9);
    const float way[3]{v.x * dt, v.y * dt, v.z * dt};
    body.velocity = v;
    if (std::abs(way[0]) <= 0.0005f && std::abs(way[1]) <= 0.0005f && std::abs(way[2]) <= 0.0005f) return;
    double* const at[3]{&body.position.x, &body.position.y, &body.position.z};
    for (int i = 0; i < 3; ++i) *at[i] += std::trunc(double{way[i]} * 4294967296.0) / 4294967296.0;
}

// A mod holds a flying body at a place. Each server step runs as in the game: Kiln's Pre, then the mod reads and orders,
// then the engine takes Kiln's velocity and moves the body by it.
struct Held {
    Harness h;
    FakeEntity* body = nullptr;
    KilnFlightAuthority a{};
    double dt = 1.0 / 60;  // of the step that ran last
    explicit Held(bool momentum = false) {
        CHECK(h.register_flight());
        body = &h.add_entity(3600);
        body->position = {0.6, 30.2, -0.4};  // off the place it is to hold, {0, 30, 0}
        a = flying(h, 3600, momentum ? h.momentum_profile() : h.hover_profile());
    }
    template <typename Order>
    void step(uint32_t clocks, const Order& order) {
        h.tick(1, clocks);
        order();
        auto wrote = h.invoke_store(false, 3600, {});
        const FlightVector v = h.invoke_store(true, 3600, wrote.velocity).velocity;
        dt = std::min(clocks / 60.0, 0.05);
        engine_moves(*body, v, clocks);
    }
    // How far it is from `place` at most, and how far it moves in one step at most, over 60 more steps.
    template <typename Order>
    std::pair<double, double> shake(const KilnVec3& place, const uint32_t (&clocks)[4], const Order& order) {
        double off = 0, moved = 0;
        for (int i = 0; i < 200; ++i) {
            const KilnVec3 was = body->position;
            step(clocks[i % 4], order);
            if (i < 140) continue;
            off = std::max(off, apart(body->position, place));
            moved = std::max(moved, apart(body->position, was));
        }
        return {off, moved};
    }
};

// What is missing to `place` from `from`, over `seconds`, at 6 m/s at most: a mod's own way to hold a place.
FlightVector towards(const KilnVec3& place, const KilnVec3& from, double seconds) {
    const FlightVector v{static_cast<float>((place.x - from.x) / seconds), static_cast<float>((place.y - from.y) / seconds),
                         static_cast<float>((place.z - from.z) / seconds)};
    const float speed = std::hypot(v.x, v.y, v.z), part = speed > 6 ? 6 / speed : 1;
    return {v.x * part, v.y * part, v.z * part};
}

void test_a_held_body_stands() {
    const KilnVec3 place{0, 30, 0};
    const uint32_t even[4]{1, 1, 1, 1};
    {
        // Worked out from the body's place: an order acts one step later, the last one isn't in that place yet, and the
        // same error is corrected twice. It swings for good.
        Held t;
        const auto [off, moved] = t.shake(place, even, [&] { t.h.fly(t.a, towards(place, t.body->position, t.dt)); });
        std::printf("held body, from its place: %.1f mm off, %.1f mm a step\n", off * 1000, moved * 1000);
        CHECK(off > 0.02 && moved > 0.02);
    }
    // Worked out from where the body will be, in steps of one length: it stands.
    Held t;
    const auto [off, moved] = t.shake(place, even, [&] {
        const auto r = t.h.read(t.a);
        t.h.fly(t.a, towards(place, r.ahead, r.ahead_seconds));
    });
    std::printf("held body, from where it will be: %.3f mm off, %.3f mm a step\n", off * 1000, moved * 1000);
    CHECK(off < 0.001 && moved < 0.001);
}

// An order that names a place: Kiln works the way out in the step that moves the body, from where it is then. It stands
// however long the steps are.
void test_a_place_order_holds_a_body() {
    const KilnVec3 place{0, 30, 0};
    const uint32_t uneven[4]{1, 3, 6, 2};
    Held t;
    double far_ahead = 0;
    const auto [off, moved] = t.shake(place, uneven, [&] {
        const auto r = t.h.read(t.a);
        if (r.command_step) far_ahead = apart(r.ahead, place);  // where this step takes it, by the order before
        CHECK(t.h.fly_to(t.a, place, 6) == KILN_FLIGHT_ACCEPTED);
    });
    std::printf("held body, by its place: %.3f mm off, %.3f mm a step\n", off * 1000, moved * 1000);
    CHECK(off < 0.001 && moved < 0.001 && far_ahead < 0.001);
    // The order reads back as it was given.
    auto said = t.h.read(t.a);
    CHECK((said.flags & KILN_FLIGHT_READING_PLACE) && apart(said.place, place) == 0 && said.max_mps == 6);
    KilnFlightReading older{};
    std::memset(&older, 0x5a, sizeof older);
    older.size = offsetof(KilnFlightReading, ahead), older.flags = 0;
    CHECK(flight_read(kOwner, &t.a, &older) == KILN_OK && !(older.flags & KILN_FLIGHT_READING_PLACE) && older.walk != 0);
    // The engine sees it stand: the rounding of the last way is no direction.
    CHECK(t.body->read_input_world_move().x == 0 && t.body->read_input_world_move().y == 0);
    // An order holds for one step: without a new one the body isn't pulled to the place.
    t.step(1, [] {});  // the last one acts
    t.body->position = {1, 30, 0};
    t.step(1, [] {});
    CHECK(std::abs(t.body->velocity.x) < 0.01);
    // A velocity order after it is a velocity again.
    for (int i = 0; i < 2; ++i) t.step(1, [&] { CHECK(t.h.fly(t.a, {2, 0, 0}) == KILN_FLIGHT_ACCEPTED); });
    CHECK(t.body->velocity.x == 2 && t.body->velocity.y == 0 && t.body->velocity.z == 0);
    said = t.h.read(t.a);
    CHECK(!(said.flags & KILN_FLIGHT_READING_PLACE) && said.place.x == 0 && said.max_mps == 0);
    // A farther place is flown towards at the greatest speed, straight at it.
    const KilnVec3 far{100, 30, 0};
    for (int i = 0; i < 2; ++i) t.step(1, [&] { CHECK(t.h.fly_to(t.a, far, 6) == KILN_FLIGHT_ACCEPTED); });
    const FlightVector v = t.body->velocity;
    CHECK(std::abs(std::hypot(v.x, v.y, v.z) - 6) < 0.001 && v.x > 5.9f);
    // Without one it is there after the one step.
    for (int i = 0; i < 2; ++i) t.step(1, [&] { CHECK(t.h.fly_to(t.a, far) == KILN_FLIGHT_ACCEPTED); });
    CHECK(apart(t.body->position, far) < 0.001);
}

// The place of an order with a pivot is the pivot's: it stays there while the body rolls and loops about it.
void test_a_place_order_holds_the_pivot() {
    Tilted t;
    auto& h = t.h;
    auto& body = *t.body;
    h.turning.engine = [](FakeEntity& e) { e.orientation = turned(heading_of(e.orientation), 0, 0); };
    const FlightVector point{-0.5f, 2, -1};
    const KilnVec3 place{0.5, 31, 0.25};
    double off = 0;
    for (int i = 0; i < 60; ++i) {
        const Quat q = turned(5 * i, 3 * i, 9 * i);
        uint32_t res = 99;
        CHECK(h.place_order(t.a, place, 0, &res, &q, &point) == KILN_OK && res == KILN_FLIGHT_ACCEPTED);
        const uint32_t clocks = 1 + i % 6;
        h.tick(1, clocks);
        engine_moves(body, h.invoke_store(true, 3060).velocity, clocks);
        if (!i) continue;
        const float turn[4]{body.orientation.x, body.orientation.y, body.orientation.z, body.orientation.w};
        const float from_feet[3]{point.x, point.y, point.z};
        const FlightVector at = rotated(turn, from_feet);
        off = std::max(off, apart({body.position.x + at.x, body.position.y + at.y, body.position.z + at.z}, place));
        CHECK(degrees_between(body.orientation, q) < 0.01);
    }
    std::printf("held pivot, rolling and looping: %.3f mm off\n", off * 1000);
    CHECK(off < 0.001);
}

void test_a_place_order_is_checked() {
    Held t;
    auto& h = t.h;
    t.step(1, [] {});
    const KilnVec3 p{1, 30, 1};
    uint32_t res = 99;
    constexpr uint32_t before_places = offsetof(KilnFlightVelocity, place);
    static_assert(before_places == 104);
    for (const uint32_t size : {before_places, uint32_t{sizeof(KilnFlightVelocity) - 1}})
        CHECK(h.place_order(t.a, p, 6, &res, nullptr, nullptr, size) == KILN_ERR_INVALID_ARGUMENT);
    // The velocity has no part in it: one that is set is unclear.
    for (const FlightVector v : {FlightVector{1, 0, 0}, FlightVector{0, -1, 0}, FlightVector{0, 0, 0.001f}})
        CHECK(h.place_order(t.a, p, 6, &res, nullptr, nullptr, sizeof(KilnFlightVelocity), v) == KILN_ERR_INVALID_ARGUMENT);
    for (const KilnVec3& bad : {KilnVec3{NAN, 30, 0}, KilnVec3{0, INFINITY, 0}, KilnVec3{0, 30, -INFINITY}})
        CHECK(h.place_order(t.a, bad, 6, &res) == KILN_ERR_INVALID_ARGUMENT);
    for (const float max : {-1.0f, NAN, -INFINITY})
        CHECK(h.place_order(t.a, p, max, &res) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(h.place_order(t.a, p, INFINITY, &res) == KILN_OK && res == KILN_FLIGHT_ACCEPTED);
    // A place no velocity reaches: the body stands.
    t.step(1, [&] { CHECK(h.fly_to(t.a, {1e300, 30, 0}) == KILN_FLIGHT_ACCEPTED); });
    t.step(1, [] {});
    CHECK(t.body->velocity.x == 0 && t.body->velocity.y == 0 && t.body->velocity.z == 0);
    // A pivot order of the size before places is still taken whole.
    CHECK(h.pivot_order(t.a, Quat{}, {0, 1, 0}, &res, {}, before_places) == KILN_OK && res == KILN_FLIGHT_ACCEPTED);
}

// What a reading says before the engine moved the body is where the body is afterwards: under orders and in the mode, in
// short and long steps, and about a pivot.
void test_reading_says_where_it_will_be() {
    Held t;
    auto& h = t.h;
    auto& body = *t.body;
    const uint32_t clocks[]{1, 3, 6, 2, 12};
    for (int i = 0; i < 60; ++i) {
        const uint32_t n = clocks[i % 5];
        KilnFlightReading r{};
        t.step(n, [&] {
            r = h.read(t.a);
            // every third step without one: the mode flies it
            if (i % 3) CHECK(h.fly(t.a, {float(i % 7) - 3, float(i % 4) - 1, float(i % 5) - 2}) == KILN_FLIGHT_ACCEPTED);
        });
        CHECK((r.flags & KILN_FLIGHT_READING_AHEAD) && apart(body.position, r.ahead) < 1e-6);
        CHECK(r.ahead_seconds == static_cast<float>(std::min(n / 60.0, 0.05)));
        // Once the movement has run there is nothing to come.
        const auto after = h.read(t.a);
        CHECK((after.flags & KILN_FLIGHT_READING_AHEAD) && after.ahead_seconds == 0 && apart(after.ahead, body.position) == 0);
    }
    // The order of this step isn't in it: it starts to act from there.
    h.tick();
    const auto before = h.read(t.a);
    CHECK(h.fly(t.a, {40, 0, 0}) == KILN_FLIGHT_ACCEPTED);
    const auto ordered = h.read(t.a);
    CHECK(apart(before.ahead, ordered.ahead) == 0 && before.ahead_seconds == ordered.ahead_seconds);
    // A body the game doesn't move is where it is.
    body.actor_flags = kFlyingBit;
    h.tick();
    auto r = h.read(t.a);
    CHECK(r.result == KILN_FLIGHT_NOT_READY && (r.flags & KILN_FLIGHT_READING_AHEAD));
    CHECK(r.ahead_seconds == 0 && apart(r.ahead, body.position) == 0);
    body.actor_flags = kReadyBit | kFlyingBit;
    // A caller of an older size gets what it knows of, the pivot too, and no flag for the rest.
    uint32_t res = 99;
    CHECK(h.pivot_order(t.a, Quat{}, {0, 1, 0}, &res) == KILN_OK && res == KILN_FLIGHT_ACCEPTED);
    h.tick();
    KilnFlightReading older{};
    std::memset(&older, 0x5a, sizeof older);
    older.size = offsetof(KilnFlightReading, ahead), older.flags = 0;
    CHECK(flight_read(kOwner, &t.a, &older) == KILN_OK && older.size == offsetof(KilnFlightReading, ahead));
    CHECK((older.flags & KILN_FLIGHT_READING_PIVOT) && !(older.flags & KILN_FLIGHT_READING_AHEAD));
    CHECK(older.ahead_seconds != 0 && older.reserved3 != 0);  // past the caller's size nothing is written
}

// Without a flight, and while the engine takes off by its own clip, Kiln moves no body: the reading says nothing of where
// it will be.
void test_reading_of_a_body_kiln_does_not_move() {
    Harness h;
    CHECK(h.register_flight());
    auto& body = h.add_entity(3601);
    body.actor_flags = kReadyBit | kGroundedBit;
    body.position = {0, 0, 0};
    const auto a = h.authority_of(h.grant_lease(3601));
    CHECK(!(h.read(a).flags & KILN_FLIGHT_READING_AHEAD));
    const auto profile = h.hover_profile();
    CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).phase == KILN_FLIGHT_TAKING_OFF);
    h.tick();
    body.action_active = true;
    h.tick(3);
    CHECK(h.read(a).phase == KILN_FLIGHT_TAKING_OFF && !(h.read(a).flags & KILN_FLIGHT_READING_AHEAD));
}

// The turn about a pivot moves the feet, and the reading counts it, with the rotation the step gives.
void test_reading_counts_the_swing() {
    Tilted t;
    auto& h = t.h;
    auto& body = *t.body;
    h.turning.engine = [](FakeEntity& e) { e.orientation = turned(heading_of(e.orientation), 0, 0); };
    const FlightVector point{-0.5f, 2, -1};
    const auto step = [&](const Quat& q, uint32_t clocks) {
        uint32_t res = 99;
        CHECK(h.pivot_order(t.a, q, point, &res, {12, -3, 7}) == KILN_OK && res == KILN_FLIGHT_ACCEPTED);
        h.tick(1, clocks);
        const auto r = h.read(t.a);
        engine_moves(body, h.invoke_store(true, 3060).velocity, clocks);
        CHECK((r.flags & KILN_FLIGHT_READING_AHEAD) && apart(body.position, r.ahead) < 1e-6);
        return r;
    };
    step(turned(0, 0, 0), 1);
    for (int i = 1; i <= 20; ++i) {
        const Quat q = turned(5 * i, 3 * i, 9 * i);
        const auto r = step(q, 1 + i % 6);
        const Quat said{r.ahead_attitude[0], r.ahead_attitude[1], r.ahead_attitude[2], r.ahead_attitude[3]};
        CHECK(degrees_between(said, q) < 0.01 && degrees_between(body.orientation, q) < 0.01);
    }
}

// A place is an order for a way, not for a speed: what the body flew at in that one step isn't left to it afterwards. It
// goes on as it flew before, or as slowly as it came to the place.
void test_a_place_order_leaves_no_speed() {
    const KilnVec3 place{0, 30, 0}, beside{1, 30, 0};
    const auto speed = [](const Held& t) { return std::hypot(t.body->velocity.x, t.body->velocity.y, t.body->velocity.z); };
    for (const bool momentum : {false, true}) {
        // From standing, one metre in one step and no further order.
        Held t(momentum);
        for (int i = 0; i < 30; ++i) t.step(1, [&] { t.h.fly_to(t.a, place); });
        t.step(1, [&] { CHECK(t.h.fly_to(t.a, beside) == KILN_FLIGHT_ACCEPTED); });
        t.step(1, [] {});
        CHECK(apart(t.body->position, beside) < 0.001 && speed(t) > 59);
        double off = 0;
        for (int i = 0; i < 60; ++i) {
            t.step(1 + i % 3, [] {});
            off = std::max(off, apart(t.body->position, beside));
        }
        std::printf("after a jump of 1 m, no further order: %.3f m off\n", off);
        CHECK(off < 0.001);

        // Followed at 10 m/s: from there the mode brakes, as after a velocity order.
        for (const bool by_place : {true, false}) {
            KilnVec3 at = t.body->position;
            for (int i = 0; i < 30; ++i) {
                at.x += 10.0 / 60;
                t.step(1, [&] { by_place ? t.h.fly_to(t.a, at) : t.h.fly(t.a, {10, 0, 0}); });
            }
            t.step(1, [] {});  // the last order acts
            CHECK(std::abs(t.body->velocity.x - 10) < 0.01);
            t.step(1, [] {});
            CHECK(t.body->velocity.x > 9.5f && t.body->velocity.x < 10);
            // A correction to the side: the way it flew is left, not the side.
            for (int i = 0; i < 2; ++i) t.step(1, [&] { t.h.fly(t.a, {10, 0, 0}); });
            const KilnVec3 ahead = t.h.read(t.a).ahead;
            t.step(1, [&] { t.h.fly_to(t.a, {ahead.x + 10.0 / 60, ahead.y, ahead.z + 1}); });
            t.step(1, [] {});
            CHECK(t.body->velocity.z > 50);
            t.step(1, [] {});
            CHECK(std::abs(t.body->velocity.z) < 0.01 && t.body->velocity.x > 9 && t.body->velocity.x < 10.1f);
            for (int i = 0; i < 400; ++i) t.step(1, [] {});
            CHECK(speed(t) < 0.01);
        }
    }
}

// The engine starts a body's clip anew whenever it goes over from standing to moving or back. A body held at a place that
// creeps, in steps of uneven length, doesn't change with every step.
void test_a_held_body_does_not_flicker() {
    const auto changes = [](double mps, const uint32_t (&clocks)[4]) {
        Held t;
        KilnVec3 at{0, 30, 0};
        const auto moves = [&] {
            const auto v = t.body->read_input_world_move();
            return v.x != 0 || v.y != 0 || v.z != 0;
        };
        for (int i = 0; i < 30; ++i) t.step(1, [&] { t.h.fly_to(t.a, at, 6); });
        CHECK(!moves());
        int n = 0;
        for (int i = 0; i < 400; ++i) {
            const bool was = moves();
            t.step(clocks[i % 4], [&] { t.h.fly_to(t.a, at, 6); });
            at.x += mps * t.dt;  // the target, moved by the engine in the same step
            n += moves() != was;
        }
        CHECK(apart(t.body->position, at) < 0.001 + mps * 0.1);  // it follows all the same, two steps behind
        return n;
    };
    const uint32_t even[4]{1, 1, 1, 1}, uneven[4]{1, 3, 1, 2};
    for (const double mps : {0.01, 0.02, 0.05, 0.059, 0.061, 0.1, 0.15}) {
        const int a = changes(mps, even), b = changes(mps, uneven);
        std::printf("held body, target at %.3f m/s: %d and %d changes\n", mps, a, b);
        CHECK(a <= 1 && b <= 1);
    }
    CHECK(changes(1, even) == 1 && changes(1, uneven) == 1);  // a body that really flies is told to the engine
}

// A target that moves: the place a mod reads is where it was at the end of the last step, and its order acts in the next
// one. So the mod names where the target will be then, two steps on. A target Kiln flies says itself where the first
// takes it.
void test_a_place_order_follows() {
    const auto worst = [](bool foresee, float acceleration) {
        Held t;
        KilnVec3 target{0, 30, 0}, was = target;
        t.body->position = target;
        double off = 0, speed = 8;
        for (int i = 0; i < 240; ++i) {
            t.step(1, [&] {
                const double n = foresee ? 2 : 0;  // the speed of the last step, over the two to come
                t.h.fly_to(t.a, {target.x + (target.x - was.x) * n, 30, target.z + (target.z - was.z) * n}, 40);
            });
            was = target;
            target.x += speed / 60;
            speed += (i / 60 % 2 ? -1 : 1) * acceleration / 60;  // faster for a second, slower for the next
            if (i >= 60) off = std::max(off, apart(t.body->position, target));
        }
        return off;
    };
    const double behind = worst(false, 0), on = worst(true, 0), changing = worst(true, 10);
    std::printf("followed target at 8 m/s: %.0f mm behind, foreseen %.3f mm, with 10 m/s2 %.1f mm\n", behind * 1000, on * 1000,
                changing * 1000);
    CHECK(std::abs(behind - 2 * 8.0 / 60) < 0.001);
    CHECK(on < 0.001 && changing < 0.010);

    // Both fly by Kiln, the second beside the first: where the first will be, and what it is ordered next.
    Held t;
    auto& second = t.h.add_entity(3602);
    second.position = {0, 30, 2};
    const auto b = flying(t.h, 3602, t.h.hover_profile());
    double off = 0;
    for (int i = 0; i < 120; ++i) {
        t.step(1, [&] {
            const FlightVector next{8, static_cast<float>(i % 40 < 20 ? 2 : -2), 0};
            const auto r = t.h.read(t.a);
            CHECK(t.h.fly(t.a, next) == KILN_FLIGHT_ACCEPTED);
            const double s = r.ahead_seconds;
            CHECK(t.h.fly_to(b, {r.ahead.x + next.x * s, r.ahead.y + next.y * s, r.ahead.z + 2}, 40) == KILN_FLIGHT_ACCEPTED);
            const auto wrote = t.h.invoke_store(false, 3602, {});
            engine_moves(second, t.h.invoke_store(true, 3602, wrote.velocity).velocity, 1);
        });
        if (i > 10) off = std::max(off, apart(second.position, {t.body->position.x, t.body->position.y, t.body->position.z + 2}));
    }
    std::printf("two flown side by side: %.3f mm off\n", off * 1000);
    CHECK(off < 0.001);
}

// A place named while the body takes off: worked out from where the body is when it flies, at the greatest speed at most.
void test_a_place_order_during_a_take_off() {
    for (const bool momentum : {false, true}) for (const float max : {6.0f, 0.0f}) {
        // At a run: the entry frame, then the first step in the air.
        Harness h;
        CHECK(h.register_flight());
        auto& body = h.add_entity(3603);
        body.actor_flags = kReadyBit | kGroundedBit;
        body.position = {0, 10, 0};
        body.velocity = {5, 0, 0};
        const auto lease = h.grant_lease(3603, KILN_CONTROL_ROLE_RIDDEN);
        with_ground_program(h);
        const auto a = h.authority_of(lease);
        const auto profile = momentum ? h.momentum_profile() : h.hover_profile();
        h.tick();
        CHECK(h.take_off(a, KILN_TAKE_OFF_RUNNING, &profile).result == KILN_FLIGHT_ACCEPTED);
        const KilnVec3 place{4, 13, 0};
        CHECK(h.fly_to(a, place, max) == KILN_FLIGHT_ACCEPTED);
        const auto step = [&](bool active) {
            const KilnVec3 was = body.position;
            const FlightVector v = h.invoke_store(active, 3603, {0, 0, 0}).velocity;
            engine_moves(body, v, 1);
            const double way = apart(body.position, was);
            CHECK(max > 0 ? std::abs(way - 0.1) < 1e-3 : way < 5.001);
            CHECK(apart(body.position, place) < apart(was, place) + 1e-3);
            return way;
        };
        // The event waits for a step in which the engine reads it; until then the ground drive moves the body.
        for (int i = 0; i < 4; ++i) {
            if (i) body.position.x += 5.0 / 60;
            forget_input(body);
            h.tick();
        }
        body.actor_flags = kReadyBit | kFlyingBit;
        step(true);
        if (max == 0) CHECK(apart(body.position, place) < 0.001);
        h.tick();
        CHECK(h.read(a).phase == KILN_FLIGHT_AIRBORNE);
        if (max > 0) step(false);
        else engine_moves(body, h.invoke_store(false, 3603, {0, 0, 0}).velocity, 1);
        const double left = std::hypot(body.velocity.x, body.velocity.y, body.velocity.z);
        CHECK(max > 0 ? left < 6.001 : left < 0.05);  // there already: nothing of the 300 m/s
        for (int i = 0; i < 60; ++i) {  // no further order: it brakes from what it flew at
            h.tick();
            const auto wrote = h.invoke_store(false, 3603, {});
            engine_moves(body, h.invoke_store(true, 3603, wrote.velocity).velocity, 1);
            CHECK(std::hypot(body.velocity.x, body.velocity.y, body.velocity.z) <= left + 0.001);
        }
    }
    // By the engine's own lift, which carries the body up while the order waits.
    Harness h;
    CHECK(h.register_flight());
    auto& body = h.add_entity(3604);
    body.actor_flags = kReadyBit | kGroundedBit;
    body.position = {0, 0, 0};
    const auto a = h.authority_of(h.grant_lease(3604));
    const auto profile = h.hover_profile();
    CHECK(h.take_off(a, KILN_TAKE_OFF_LIFT, &profile).phase == KILN_FLIGHT_TAKING_OFF);
    CHECK(h.fly_to(a, {50, 3, 0}, 6) == KILN_FLIGHT_ACCEPTED);
    body.action_active = true;
    for (int i = 0; i < 90; ++i) {
        h.tick();
        body.position.y = 2.0 * i / 90;
        CHECK(h.invoke_store(true, 3604).velocity.x == 99);  // the lift is the engine's
    }
    body.action_active = false;
    body.actor_flags = kReadyBit | kFlyingBit;
    h.tick();
    const auto first = h.invoke_store(true, 3604).velocity;
    CHECK(std::abs(std::hypot(first.x, first.y, first.z) - 6) < 0.001 && first.x > 5.9f && first.y > 0);
}

// Down at a run under orders that name places: they steer it to the touch-down, and one that ends leaves the way it had.
void test_a_place_order_in_a_running_landing() {
    Held t;
    t.body->position = {0, 2, 0};
    t.body->collider_ground_distance = 2;
    KilnVec3 at = t.body->position;
    const auto follow = [&](double down) {
        at.x += 12.0 / 60, at.y -= down / 60;
        CHECK(t.h.fly_to(t.a, at, 20) == KILN_FLIGHT_ACCEPTED);
    };
    for (int i = 0; i < 10; ++i) t.step(1, [&] { follow(0); });
    CHECK(t.h.land(t.a, KILN_LAND_RUNNING).refusal == KILN_LANDING_OK);
    for (int i = 0; i < 10; ++i) t.step(1, [&] { follow(1); });
    CHECK(t.h.read(t.a).phase == KILN_FLIGHT_LANDING && t.h.stops() == 0);
    CHECK(std::abs(t.body->velocity.x - 12) < 0.01 && std::abs(t.body->velocity.y + 1) < 0.01);
    // One metre to the side in one step, then none: on at 12 m/s, and down.
    t.step(1, [&] { at.z += 1; CHECK(t.h.fly_to(t.a, at) == KILN_FLIGHT_ACCEPTED); });
    t.step(1, [] {});
    CHECK(t.body->velocity.z > 50);
    t.step(1, [] {});
    CHECK(std::abs(t.body->velocity.x - 12) < 0.1 && std::abs(t.body->velocity.z) < 0.1 && t.body->velocity.y == -3);
    // Settling is Kiln's: a place has to wait, as a velocity has.
    CHECK(t.h.cancel(t.a).phase == KILN_FLIGHT_AIRBORNE);
}

// A step after a long pause: the engine moves a body by 0.05 s at most, so the greatest speed says how far it gets.
void test_a_place_order_after_a_pause() {
    const KilnVec3 far{400, 60, 300};
    for (const uint32_t clocks : {3u, 60u, 60u * 30}) {
        Held t;
        for (int i = 0; i < 30; ++i) t.step(1, [&] { t.h.fly_to(t.a, {0, 30, 0}, 6); });
        t.step(1, [&] { t.h.fly_to(t.a, far, 6); });
        const KilnVec3 was = t.body->position;
        t.step(clocks, [] {});
        CHECK(std::abs(apart(t.body->position, was) - 0.3) < 1e-3);
        t.step(1, [] {});
        CHECK(apart(t.body->position, was) < 0.31);  // and it goes no farther
        // A place that is near enough is reached in the one step, however long that is.
        const KilnVec3 at = t.body->position, near{at.x + 0.2, at.y, at.z - 0.1};
        t.step(1, [&] { t.h.fly_to(t.a, near, 6); });
        t.step(clocks, [] {});
        CHECK(apart(t.body->position, near) < 0.001);
    }
}

// A flight that ends under a place order takes nothing with it: Kiln writes no velocity after it.
void test_a_place_order_ends_with_the_flight() {
    enum End { Dies, Gone, Released, Dropped, KnockedDown };
    for (const End end : {Dies, Gone, Released, Dropped, KnockedDown}) {
        Held t;
        for (int i = 0; i < 10; ++i) t.step(1, [&] { t.h.fly_to(t.a, {0, 30, 0}, 6); });
        t.h.tick();
        t.h.invoke_store(true, 3600);
        CHECK(t.h.fly_to(t.a, {400, 30, 0}) == KILN_FLIGHT_ACCEPTED);
        switch (end) {
            case Dies: t.body->actor_flags = kReadyBit | kFlyingBit | kDeadBit; break;
            case Gone: t.body->exists = false; break;
            case Released: CHECK(t.h.broker.release(kOwner, t.a.lease) == KILN_OK); break;
            case Dropped: CHECK(t.h.land(t.a, KILN_LAND_DROP).refusal == KILN_LANDING_OK); break;
            case KnockedDown: t.body->actor_flags = kReadyBit; break;
        }
        for (int i = 0; i < 5; ++i) {
            t.h.tick();
            CHECK(t.h.invoke_store(true, 3600).velocity.x == 99 && t.h.invoke_store(false, 3600).velocity.x == 99);
            CHECK(!t.h.available_reading(t.a));
        }
    }
}

// The reading says where the engine really leaves the body: a way of 0.5 mm or less on every axis is none, and in the step
// that sends the stop event the engine flies the body by itself.
void test_reading_knows_the_engines_steps() {
    Held t;
    for (const FlightVector& v : {FlightVector{0.02f, 0, 0}, FlightVector{0.029f, -0.029f, 0.029f}, FlightVector{0.031f, 0, 0},
                                  FlightVector{0.01f, 0.2f, 0}}) {
        for (int i = 0; i < 3; ++i) {
            KilnFlightReading r{};
            t.step(1, [&] { r = t.h.read(t.a); CHECK(t.h.fly(t.a, v) == KILN_FLIGHT_ACCEPTED); });
            CHECK((r.flags & KILN_FLIGHT_READING_AHEAD) && r.ahead_seconds > 0 && apart(r.ahead, t.body->position) < 1e-6);
        }
    }
    CHECK(t.h.land(t.a, KILN_LAND_DROP).refusal == KILN_LANDING_OK);
    t.h.tick(1, 1, false);  // before the programs run: the mods' turn
    CHECK(!t.h.available_reading(t.a));
}

}  // namespace

int main() {
    test_registration_and_gamefunctions_current_entity_id();
    test_grounded_takeoff_collider_gate_and_retry();
    test_hover_momentum_and_profiles();
    test_open_ceiling_needs_no_ground();
    test_controlled_landing_and_post_landing_handoff();
    test_authority_driver_loss_and_ridden_gate();
    test_dependency_loss_and_registration_rollback();
    test_flight_ledger_gate();
    test_idle_interrupt_and_renewal();
    test_landing_requires_current_evidence();
    test_player_flight_switch_and_limits();
    test_velocity_orders();
    test_ground_order_on_level_and_uneven_ground();
    test_ground_order_stops();
    test_ground_order_to_a_place_and_with_an_attitude();
    test_readings();
    test_take_off_entry();
    test_take_off_while_the_lease_waits();
    test_falling_retake_and_modes();
    test_in_air_notes();
    test_running_take_off();
    test_running_take_off_keeps_its_run();
    test_running_take_off_is_no_jump();
    test_ground_pivot_command();
    test_running_needs_its_event();
    test_landing_checks();
    test_landing_exclusions();
    test_look_schedule();
    test_checked_landing();
    test_running_landing();
    test_landing_natural_ground();
    test_landing_on_natural_ground();
    test_running_on_slopes();
    test_running_down_a_slope_after_orders();
    test_attitude_written_with_orders();
    test_attitude_input();
    test_attitude_levelled();
    test_attitude_held_between_orders();
    test_attitude_levelled_after_the_end();
    test_attitude_from_the_stop_event();
    test_attitude_only_in_the_air();
    test_attitude_note_ends();
    test_attitude_off_alone();
    test_attitude_reading();
    test_pivot_stays();
    test_pivot_needs_the_turn();
    test_pivot_at_an_obstacle();
    test_pivot_in_a_running_landing();
    test_pivot_input();
    test_world_edge();
    test_flight_without_a_rider();
    test_touchdown_belongs_to_the_engine();
    test_flight_body();
    test_flight_body_missing();
    test_flight_contact();
    test_flight_contact_missing();
    test_flight_struct_sizes();
    test_take_off_breaks_a_landing_off();
    test_default_limits_are_the_creatures_own_speed();
    test_running_landing_reading();
    test_no_yes_behind_an_error();
    test_running_take_off_without_its_event();
    test_over_but_in_the_air();
    test_knocked_down_while_landing();
    test_water_ends_a_flight();
    test_take_off_out_of_the_water();
    test_drop();
    test_flight_waits_for_a_body_that_is_not_ready();
    test_flight_suspended_when_world_collider_not_ready();
    test_a_collider_without_its_world_ends_no_flight();
    test_flight_ends_when_nobody_can_steer();
    test_landing_waits_for_a_body_that_is_not_ready();
    test_many_flyers_share_the_query();
    test_a_refused_owner_holds_nobody_up();
    test_no_looks_for_an_older_flight();
    test_older_calls_keep_their_rules(false);
    test_older_calls_keep_their_rules(true);
    test_older_landing_keeps_its_answers(false);
    test_older_landing_keeps_its_answers(true);
    test_nobody_flies_reads_nothing();
    test_landing_through_a_hiccup();
    test_running_goes_down_to_the_ground();
    test_running_looks_one_step_ahead();
    test_height_between_long_rays();
    test_landing_wide_body();
    test_landing_site_past_the_edge();
    test_ground_program_dependencies();
    test_ground_cleanup_and_resubmission();
    test_jump_capability_on_world_change();
    test_a_held_body_stands();
    test_reading_says_where_it_will_be();
    test_reading_of_a_body_kiln_does_not_move();
    test_reading_counts_the_swing();
    test_a_place_order_leaves_no_speed();
    test_a_held_body_does_not_flicker();
    test_a_place_order_follows();
    test_a_place_order_during_a_take_off();
    test_a_place_order_in_a_running_landing();
    test_a_place_order_after_a_pause();
    test_a_place_order_ends_with_the_flight();
    test_reading_knows_the_engines_steps();
    test_a_place_order_holds_a_body();
    test_a_place_order_holds_the_pivot();
    test_a_place_order_is_checked();
    std::printf("creature_control flight runtime: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
