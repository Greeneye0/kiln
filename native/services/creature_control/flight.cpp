// SPDX-License-Identifier: MIT
// gate: binder creatureState (an exact active control lease feeds kiln.world and the checked native velocity stores)
#include <algorithm>
#include <bit>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <limits>
#include <mutex>
#include <string>
#include <string_view>
#include <tuple>
#include <unordered_set>
#include <utility>

#include "../creatures/kiln_creatures_internal.h"
#include "../world/kiln_world_airborne_internal.h"
#include "../world/kiln_world_lifetime_internal.h"
#include "flight_attitude.h"
#include "flight_contact.h"
#include "flight_landing.h"
#include "flight_momentum.h"
#include "flight_profiles.h"
#include "game_functions/creatureFlight.g.h"
#include "game_functions/world.g.h"
#include "ground.h"
#include "internal.h"
#include "services/kiln_attachments.h"
#include "services/kiln_caps.h"
#include "services/kiln_queries.h"
#include "services/kiln_registry.h"
#include "services/kiln_registry_declared.h"

namespace kcc {
namespace {

constexpr KilnStr kInput{"ActorInput", 10}, kStart{"StartFlyingEvent", 16}, kStop{"StopFlyingEvent", 15},
    kEnter{"EnterFlyingStateEvent", 21};
constexpr uint64_t kFlying = uint64_t{1} << 39, kGrounded = 1;
constexpr uint64_t kTakeoffRetryNs = kSecond / 4;
constexpr double kGroundRayNear = 40, kGroundRayFar = 250;  // the long ray only every sixth step
constexpr uint64_t kGroundRayFarEvery = 6;
constexpr uint32_t kEntrySteps = 10;  // a take-off at a run gives up when the engine hasn't flown after these
// The landing answer: ground within reach, looked at for one body a step, and as old as half a second at most.
constexpr double kAboveFloor = 0.08, kSupportDepth = 0.5, kReachSide = 3, kReachDown = 32;
constexpr uint64_t kLookEvery = 6, kLookFresh = 30;
constexpr float kLookBelow = 35;
// A landing at a run: it sinks at this speed without an order and stops on contact, or after skimming this long. Under
// velocity orders a step counts as skimming only while something carries the body: ordered down, it came down by less
// than kRunCarried of that.
constexpr float kRunSink = 3, kRunCheckHeight = 3, kRunContact = 0.02f, kRunSkim = 0.3f;
constexpr uint32_t kRunSkimSteps = 10;
constexpr double kRunCarried = 0.9, kRunDown = 0.01;  // of the way ordered; m/s, slower than that is level
constexpr uint64_t kRunPatience = 5 * kSecond;
// How long a flight waits for a body that is not ready for gameplay. The terrain or the scene there usually comes back
// within a few seconds; after this long nobody can steer the body any more.
constexpr uint64_t kReadyPatience = 30 * kSecond;
// The ground a creature can stand on: no steeper than this, nor than its slidingAngle less the margin.
constexpr double kSteepest = 45, kSlideMargin = 5;
constexpr double kCornerReach = 1.41;  // a corner may differ from the middle by this times the half width: 45 degrees
constexpr double kCornerRayMargin = 0.07;
// The volume query reads whole 0.5 m cells and can't prove a partly filled one, so the box starts on the next cell
// boundary above the ground, as the rider rescue's does (world/rider_landing_checks.h, voxel_floor).
constexpr double kVoxelCell = 0.5, kVoxelFloorGap = 0.001953125;
// The game deletes a creature that leaves the world sideways. A flying body's middle stays this far inside; the game
// moves a body by at most this much time in one step.
// kiln-game-value: kept: the most the game moves a body in one server step, measured in a lab and reviewed with the ridden-flight design; no field of the game holds it
constexpr double kEdgeMargin = 1, kEdgeStep = 0.05;
// A way of this or less on every axis is none to the game's movement step (docs/re/flight-body.md), in metres.
constexpr double kNoWay = 0.0005;  // kiln-game-value: kept: a float in the movement step's own code, no symbol names it
// A body an order holds at a place stands from this way on, and moves again from that speed on. The game starts its clip
// anew at each change, so the second is more than a target makes that creeps in steps of uneven length.
constexpr double kHeldWay = 0.001, kHeldSpeed = 0.2;  // kiln-game-value: not a game value: Kiln's own bounds for standing at a place
constexpr float kFarthestPoint = 16;  // kiln-game-value: not a game value: Kiln's bound for a point of a body, as for a flight's own body
constexpr uint32_t kStopSequence = 20;  // Flying.stopFlyingSequence, 16 bytes (types_guard.h)
// A ground order (KILN_FLIGHT_VELOCITY_ON_GROUND): the feet ride this far above the surface. It looks ahead at the
// body's front and at least a metre on, about a metre apart, at three places at most, and stops at water deeper than
// half a metre or a third of the body's height.
constexpr double kWalkGap = 0.1, kWalkAhead = 1, kWalkWater = 0.5, kWalkStand = 0.3;  // kiln-game-value: not a game value: Kiln's own bounds for a flyer that walks
constexpr int kWalkLooks = 3;
constexpr uint32_t kRidingSwitches = KILN_WORLD_RIDING_CARRY | KILN_WORLD_RIDING_FLIGHT;
constexpr char kRiddenRow[] = "creature_control.flight.ridden";
constexpr char kRiddenAvailable[] = R"(players can fly on creatures; off with "riding": {"playerFlight": false})";
constexpr char kBodyRow[] = "creature_control.flight.body";
constexpr char kBodyAvailable[] = "a flight can give the creature a collision body of its own, which turns with it in the air";
constexpr char kLandingAvailable[] = "controlled landing with registered-collider clearance: known shapes, terrain and "
                                     "buildings are checked; a shape the game hasn't registered yet isn't seen";

struct Landing {
    KilnVec3 site{};
    uint64_t started = 0, last_safe = 0, stop_sent_ns = 0;
    bool active = false, aborted = false, stop_sent = false;
    bool running = false;                  // LandingStyle.Running: no approach, it touches down on its way
    bool drop = false;                     // LandingStyle.Drop: the engine stops flying it at once, wherever it is
    uint32_t why = KILN_LANDING_PENDING;   // the last reason the way down wasn't safe
    uint32_t skim = 0;                     // steps just above the ground without contact
    double was_y = 0;                      // at a run: the body's height at the last step, and that step's length
    float was_dt = 0;
    uint64_t clear_step = 0;               // the step the body's box over the site was last found free, 0: not
    uint64_t box_turn = 0;                 // the step it last had the volume query to itself
    float fall = 0;                        // at a run without an order: how fast the ground ahead falls away, m/s
};

// One look at a place: the ground and water, then the body's box over it.
struct Look {
    KilnVec3 at{}, surface{};
    uint64_t step = 0;  // 0: never looked
    uint32_t ground = KILN_LANDING_PENDING, volume = KILN_LANDING_PENDING;
    bool has_surface = false, water_unchecked = false;
};

struct Flight {
    KilnOwner owner;
    KilnFlightAuthority authority;
    FlightTuning tuning;
    uint64_t start_ns, command_step = 0, last_start_ns = 0;
    FlightStoreWitness stores{};
    uint32_t mode = KILN_FLIGHT_HOVER;
    FlightPhase phase = FlightPhase::TakingOff;
    bool start_sent = false;
    bool reached_air = false;
    FlightVector move{}, look{}, velocity{};
    float clearance = -1;
    Landing landing{};
    MomentumTuning momentum{};
    bool velocity_order = false;  // the newest order (command_step) is `order`, not a direction in `move`
    FlightVector order{};
    bool tilted = false;  // `order` came with an attitude
    float attitude[4]{};
    bool pivoted = false;  // and with the point it turns about, else the feet
    float pivot[3]{};
    bool placed = false;  // `order` is worked out in each Pre from `place`, at `place_mps` at most (0: no limit)
    KilnVec3 place{};
    float place_mps = 0;
    bool held = false;       // at its place: the engine sees it stand
    bool keep_down = false;  // `order` stays on the ground: its height comes from the ground (walk_velocity)
    uint32_t walk = 0;       // KILN_FLIGHT_WALK_*: what became of such an order in this step
    bool walked = false;     // `stand`: where the last step of such an order took it, at the height it needed there
    KilnVec3 stand{};
    bool to_place = false;   // the step before this Pre went to a place, and `before` is the velocity from before it
    FlightVector before{};
    FlightTurn ran{};      // what the step before this Pre was given, all zero when Kiln gave it nothing
    bool shaped = false;  // `body` is what it collides with in the air (flight_contact.h)
    KilnFlightBody body{};
    bool read = false;            // somebody reads this flight, so what it hits is kept
    KilnFlightContact contact{};  // the last one, step 0: none
    bool passive = false;   // a body a lease reads that flies without a take-off of Kiln's: watched, never written
    bool coasting = false;  // faster than the mode's limits on purpose: the mode brakes it, no jump down to them
    bool running = false;   // TakeOffStyle.Running: until the engine flies, the ground drive moves the body
    uint32_t entry_steps = 0;
    uint32_t ground = KILN_FLIGHT_GROUND_UNKNOWN;
    float height = -1;
    uint64_t far_step = 0;  // the step of the last long ray that found the answer in `ground`, 0: none
    double seen_from = 0;   // the body's y when `height` was last known
    bool answers = false;   // somebody reads this flight or wants to land it: its landing answer is kept ready
    Look below{}, chosen{};        // the landing answers: right below, and the place last asked for
    KilnVec3 chosen_at{};
    bool chosen_new = false;       // that place hasn't had its look yet
    uint64_t asked = 0, looked = 0;  // the steps of the last ask for that place and of this body's last look
    uint32_t broken = KILN_LANDING_PENDING;  // why the last landing was broken off by itself
    bool waits = false;        // the body isn't ready for gameplay: the flight and its orders stay
    uint64_t waits_since = 0;  // in ns, while `waits`
};

struct Frame {
    KilnOwner owner;
    KilnFlightAuthority authority;
    FlightVector move, look, velocity;
    bool start, stop, flying, allow_active_store;
    bool ordered = false;  // the velocity is the caller's own order
    bool enter = false;    // the start event is the engine's EnterFlyingStateEvent: no sequence, no waiting
    bool quiet = false;    // no ActorInput: the ground drive writes it until the engine flies
    FlightVector turn{};   // the part of `velocity` that keeps the order's point of the body where it is
    float seconds = 0;     // how long the engine moves the body by `velocity`: the step, at most kEdgeStep
    bool input_written = false, start_enqueued = false;
    mutable bool stop_enqueued = false;
    mutable uint32_t stores_observed = 0;
};

struct FlyingEvent {
    int64_t timestamp;
    KilnEntity target;
    uint32_t reserved;
};

const KilnWorldApi* world = nullptr;
const KilnQueriesApi* queries = nullptr;
const KilnCapsApi* caps = nullptr;
bool landing_ready = false;
const KilnRegistryDeclaredApi* profiles = nullptr;
// What hangs on what, as kiln.attachments told: handle -> parent, child. Tick thread.
std::unordered_map<KilnHandle, std::pair<KilnEntity, KilnEntity>> attached;
KilnHandle attach_watch = 0;
bool run_available = false;
int64_t storage_offset = -1;
KilnHandle program = 0;
int32_t input_slot = -1;
uint32_t input_hash = 0, actor_hash = 0, velocity_hash = 0, flying_hash = 0, dynamic_hash = 0;
uint32_t locomotion_hash = 0;  // 0: a body in the water can't be told from one that falls
GroundLayout input_layout{};
namespace flying = kiln::gate::functions::creatureFlight::flyingStep;
using ActiveTap = flying::tap_activeVelocityStore;
using NeutralTap = flying::tap_neutralVelocityStore;
KilnHandle active_tap = 0, neutral_tap = 0;
std::atomic<bool> stores_faulted{false};
bool registered = false, landing_available = false, profiles_available = false, entry_available = false;
uint32_t movement_hash = 0;
uint32_t collider_config_hash = 0, collider_hash = 0, transform_hash = 0, slope_hash = 0;
uint32_t reported = KILN_CAP_REASON_SESSION;
uint64_t epoch = 0, step = 0, now_ns = 0;
// kiln.world: which creatures are in the air (so a rider thrown off there falls protected) and the riding switches
const KilnWorldAirborneInternalApi* airborne = nullptr;
const KilnWorldLifetimeInternalApi* ledger = nullptr;  // the incarnations those notes carry
std::unordered_map<KilnEntity, uint32_t> noted_in_air;  // tick thread: body -> incarnation, as last told
bool ridden_held = false;
uint32_t ridden_reported = KILN_CAP_REASON_SESSION;
std::string ridden_said;
uint32_t body_reported = KILN_CAP_REASON_SESSION;
std::atomic<uintptr_t> server_storage{0};
std::atomic<bool> frame_ready{false};
// The lines a flying body doesn't cross: kEdgeMargin inside the sides of the playable area. Unknown: none. Tick thread.
struct Edge {
    bool known = false;
    double min_x = 0, max_x = 0, min_z = 0, max_z = 0;
};
Edge edge;
uint64_t box_step = 0;  // the step a landing body last had the volume query to itself
// The tick thread owns the map and publishes the worker frame at the server Pre job barrier.
// Ground programs read ownership on workers, so map and phase changes share flights_mu with flight_owns_body.
std::mutex flights_mu;
std::unordered_map<KilnEntity, Flight> flights;
std::unordered_set<uint64_t> soft_warned;  // (owner << 3) | kind: once per owner and soft limit per world
std::vector<Frame> frames;
std::vector<std::string> said;  // tick thread: what flight_pre found under flights_mu, logged once it has let go

constexpr uint32_t kWarnProfile = 0, kWarnDefaultsClamp = 1, kWarnFlightBody = 2, kWarnFlightPivot = 3;

void warn_soft_once(KilnOwner owner, uint32_t kind, const char* fmt, ...) {
    {
        std::lock_guard lock(flights_mu);
        if (!soft_warned.insert((owner << 3) | (kind & 7u)).second) return;
    }
    char buf[384];
    va_list args;
    va_start(args, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, args);
    va_end(args);
    logf(KILN_LOG_WARN, "%s", buf);
}

KilnStr str(std::string_view text) { return {text.data(), text.size()}; }

// A flight that is over. Its record stays, for the next take-off to choose anew, but it says nothing about a body the
// engine flies since then: that one is in the air without a flight of Kiln's.
bool over(const Flight& f) { return f.phase == FlightPhase::Grounded || f.phase == FlightPhase::TimedOut; }

bool match(const KilnFlightAuthority& a, const KilnFlightAuthority& b) {
    return a.lease == b.lease && a.transition_sequence == b.transition_sequence &&
           a.body.world_epoch == b.body.world_epoch && a.body.body_generation == b.body.body_generation &&
           a.body.entity == b.body.entity && !a.body.reserved && !b.body.reserved;
}

bool capability_available(std::string_view name) {
    KilnCapRow row{};
    row.size = sizeof row;
    return caps->find(str(name), &row) == KILN_OK && row.state == KILN_CAP_AVAILABLE;
}

bool riding_answers() {
    return airborne && airborne->header.size >= offsetof(KilnWorldAirborneInternalApi, riding) + sizeof(airborne->riding) &&
           airborne->riding;
}

// A player flies on a creature when the server's two riding switches are on (any thread).
bool player_flight_allowed() {
    return !ridden_held && riding_answers() && (airborne->riding() & kRidingSwitches) == kRidingSwitches;
}

bool available() {
    return flight_runtime_allowed() && !stores_faulted.load(std::memory_order_acquire) &&
           server_storage.load(std::memory_order_acquire) != 0;
}

bool allowed(KilnOwner owner, const KilnFlightAuthority& a) {
    return a.body.world_epoch == epoch && !world_stopping(epoch) &&
           g_broker->with_flight_authority(owner, a.lease, a.body, a.transition_sequence, player_flight_allowed(), nullptr, nullptr);
}

// The calls of 0.2.0-dev.33.28, about a lease that isn't allowed: one that still waits for its body is no refusal, ask again once it is
// Active. The calls of 33.x say NO_AUTHORITY there.
bool waits(KilnOwner owner, const KilnFlightAuthority& a) {
    return a.body.world_epoch == epoch && !world_stopping(epoch) &&
           g_broker->waiting_for_flight(owner, a.lease, a.body, player_flight_allowed());
}

// The collider's last ground distance, when it has one.
bool collider_distance(KilnEntity entity, float* out) {
    if (!collider_hash) return false;
    uint32_t n = 0;
    const auto* collider = static_cast<const uint8_t*>(world->component(entity, collider_hash, &n));
    const uint32_t need = std::max({g_layout.collider_enabled + 1, g_layout.collider_result_set + 1,
                                    g_layout.collider_ground_distance + static_cast<uint32_t>(sizeof(float))});
    if (!collider || n < need) return false;
    if (!collider[g_layout.collider_enabled] || !collider[g_layout.collider_result_set]) return false;
    std::memcpy(out, collider + g_layout.collider_ground_distance, sizeof *out);
    return std::isfinite(*out);
}

bool collider_ready(KilnEntity entity) {
    float distance = 0;
    return collider_distance(entity, &distance);
}

// ResolveActorCollider snaps CurrentTransform back to LastTransform every step when isWorldColliderReady is 0. A body
// whose collider is off (isEnabled 0) it leaves alone before it looks at that.
bool collider_world_ready(KilnEntity entity) {
    if (!collider_hash) return true;
    uint32_t n = 0;
    const auto* collider = static_cast<const uint8_t*>(world->component(entity, collider_hash, &n));
    if (!collider || n <= std::max(g_layout.collider_world_ready, g_layout.collider_enabled)) return true;
    return collider[g_layout.collider_world_ready] != 0 || collider[g_layout.collider_enabled] == 0;
}

// The state flags alone, whether or not the body is ready or alive.
bool actor_flags(KilnEntity entity, uint64_t* flags) {
    uint32_t n = 0;
    const auto* a = static_cast<const uint8_t*>(world->component(entity, actor_hash, &n));
    if (!a || n < g_layout.actor_state + sizeof(uint64_t)) return false;
    std::memcpy(flags, a + g_layout.actor_state, sizeof *flags);
    return true;
}

// The game's own word for a body that swims or dives. It never raises the grounded flag there: the water holds the body,
// and a flight that ended in it is over as on the ground.
bool in_water(KilnEntity entity) {
    if (!locomotion_hash) return false;
    uint32_t n = 0;
    const auto* moves = static_cast<const uint8_t*>(world->component(entity, locomotion_hash, &n));
    if (!moves || n <= g_layout.locomotion_state) return false;
    const uint8_t state = moves[g_layout.locomotion_state];
    return state == g_layout.swimming || state == g_layout.diving;
}

// On the ground or in the water.
bool standing(KilnEntity entity) {
    uint64_t flags = 0;
    return actor_flags(entity, &flags) && !(flags & kFlying) && ((flags & kGrounded) || in_water(entity));
}

enum class Body : uint8_t { Gone, Dead, NotReady, Ready };

// NotReady: the game says so while the terrain or the scene at the body isn't loaded (Actor.IsReadyForGameplay == 0
// or MovementCollider.isWorldColliderReady == 0). ResolveActorCollider holds CurrentTransform in place then, while the
// body keeps its flying flag and takes the word back by itself once a player is near again.
Body read_body(KilnEntity entity, uint64_t* flags, bool* action) {
    uint32_t n = 0;
    const auto* a = static_cast<const uint8_t*>(world->component(entity, actor_hash, &n));
    if (!a || n < g_layout.actor_state + sizeof(uint64_t) || n <= g_layout.actor_play_state) return Body::Gone;
    std::memcpy(flags, a + g_layout.actor_state, sizeof *flags);
    *action = (a[g_layout.actor_play_state] & (1u << g_layout.bit_active)) != 0;
    if (*flags & (uint64_t{1} << g_layout.bit_dead)) return Body::Dead;
    if (!(*flags & (uint64_t{1} << g_layout.bit_ready)) || !collider_world_ready(entity)) return Body::NotReady;
    return Body::Ready;
}

bool body_not_ready(KilnEntity entity) {
    uint64_t flags = 0;
    bool action = false;
    return read_body(entity, &flags, &action) == Body::NotReady;
}

bool read_actor(KilnEntity entity, uint64_t* flags, bool* action) {
    return read_body(entity, flags, action) == Body::Ready;
}

bool has_flight_input(KilnEntity entity) {
    uint32_t size = 0;
    return world->component(entity, input_hash, &size) && size >= input_layout.input.size;
}

bool velocity_of(KilnEntity entity, FlightVector& v) {
    uint32_t n = 0;
    const void* data = world->component(entity, velocity_hash, &n);
    if (!data || n != sizeof v) return false;
    std::memcpy(&v, data, sizeof v);
    return std::isfinite(v.x) && std::isfinite(v.y) && std::isfinite(v.z);
}

bool position_of(KilnEntity entity, KilnVec3& p) {
    return world->position(entity, &p) == KILN_OK && std::isfinite(p.x) && std::isfinite(p.y) && std::isfinite(p.z);
}

bool declared_profile(bool momentum, bool require_staged, DeclaredFlightProfile* out, std::string* warning = nullptr) {
    char value[8192]{};
    size_t length = 0;
    if (profiles->resolved_json(str("kiln:movementProfiles"), value, sizeof value, &length) != KILN_OK ||
        length == 0 || length >= sizeof value) return false;
    return read_declared_flight_profile(std::string_view(value, length), momentum, require_staged, out, warning);
}

bool body_defaults(KilnOwner owner, KilnEntity entity, const void* flying, float multiplier, FlightTuning* out) {
    // creatures.speed.run is Movement.dataStorage[4], which is copied to the body's Movement on spawn.
    uint32_t size = 0;
    const auto* movement = static_cast<const uint8_t*>(world->component(entity, movement_hash, &size));
    if (!movement || size != 80) return false;
    constexpr uint32_t move_run = 8 + 4 * sizeof(float);
    float run = 0, acceleration = 0;
    std::memcpy(&run, movement + move_run, sizeof run);
    // The creature's own speed is its template's. The living body's holds what speed factors, top speeds and mods' own
    // writes made of it, and a slowed or hurried creature flies no differently.
    if (world->header.size >= sizeof(KilnWorldTemplateReadApi)) {
        const auto* templates = reinterpret_cast<const KilnWorldTemplateReadApi*>(world);
        uint8_t own[80]{};
        uint32_t own_size = 0;
        float own_run = 0;
        if (templates->template_read && templates->template_read(entity, movement_hash, own, sizeof own, &own_size) == KILN_OK &&
            own_size == sizeof own) {
            std::memcpy(&own_run, own + move_run, sizeof own_run);
            if (std::isfinite(own_run) && own_run >= 0.5f) run = own_run;
        }
    }
    std::memcpy(&acceleration, flying, sizeof acceleration);
    // A mod's speed change (held, slowed, faster) is not the creature's own speed, and it may end during the flight.
    const auto* creatures = static_cast<const KilnCreaturesInternalApi*>(
        g_api->service(str(KILN_CREATURES_INTERNAL_SERVICE), KILN_CREATURES_INTERNAL_VERSION));
    float own = 0;
    if (creatures && creatures->header.version == KILN_CREATURES_INTERNAL_VERSION &&
        creatures->header.size >= offsetof(KilnCreaturesInternalApi, own_run_speed) + sizeof(creatures->own_run_speed) &&
        creatures->own_run_speed(entity, &own) == KILN_OK)
        run = own;
    if (!std::isfinite(run) || run < 0.5f || !std::isfinite(acceleration) || acceleration < 0.5f) return false;
    const float raw_accel = acceleration * multiplier;
    const float horiz = std::min(run, 60.0f);
    const float accel = std::clamp(raw_accel, 0.5f, 60.0f);
    if (run > 60.0f || raw_accel < 0.5f || raw_accel > 60.0f)
        warn_soft_once(owner, kWarnDefaultsClamp,
                       "default flight profile clamped body run=%.6g (cap 60 m/s) / accel=%.6g (cap 0.5..60 m/s^2) as documented; pass an explicit FlightProfile to exceed default caps",
                       run, raw_accel);
    *out = {horiz, std::min(run, 4.0f), accel, 24};
    return true;
}

uint32_t ground_below(KilnOwner owner, const KilnVec3& p, double down, float* height) {
    constexpr double kStartBias = 0.08;
    KilnQueryRayRequest ray{sizeof(KilnQueryRayRequest), 0, {p.x, p.y + kStartBias, p.z}, {p.x, p.y - down, p.z}};
    KilnQueryRayResult hit{};
    hit.size = sizeof hit;
    if (queries->ray_voxels_by(owner, &ray, &hit) != KILN_OK || !hit.ok) return KILN_FLIGHT_GROUND_UNKNOWN;
    if (!hit.hit) return KILN_FLIGHT_GROUND_NONE;
    if (!std::isfinite(hit.position.y) || hit.position.y > p.y + 0.02) return KILN_FLIGHT_GROUND_UNKNOWN;
    *height = static_cast<float>(std::max(0.0, p.y - hit.position.y));
    return KILN_FLIGHT_GROUND_FOUND;
}

// The ground under a flying body: a short ray every step, and while that finds nothing a long one every sixth step.
// Terrain and player buildings; a prop of the game isn't seen.
void look_down(Flight& f) {
    KilnVec3 p{};
    float height = -1;
    uint32_t ground = KILN_FLIGHT_GROUND_UNKNOWN;
    if (position_of(f.authority.body.entity, p)) ground = ground_below(f.owner, p, kGroundRayNear, &height);
    if (ground != KILN_FLIGHT_GROUND_NONE) {
        f.far_step = 0;
    } else if (f.far_step && step - f.far_step < kGroundRayFarEvery) {
        // The last long answer holds; the body's own way up or down since then is known.
        if (f.ground == KILN_FLIGHT_GROUND_FOUND) f.height = static_cast<float>(f.height + (p.y - f.seen_from));
        f.seen_from = p.y;
        return;
    } else {
        ground = ground_below(f.owner, p, kGroundRayFar, &height);
        f.far_step = step;
    }
    f.ground = ground;
    f.height = ground == KILN_FLIGHT_GROUND_FOUND ? height : -1;
    f.seen_from = p.y;
}

struct LandingEnvelope {
    float radius, height, release;  // radius: half the collider's width
    float step_voxels, step_props;  // what the body walks up by itself
    double slope;                   // the tangent of the steepest ground it can stand on
};

// SlopeConfig is the entity's own; without one, or without an angle in it, the steepest is the game's 45 degrees.
double steepest_ground(KilnEntity entity) {
    double degrees = kSteepest;
    uint32_t n = 0;
    const auto* slopes =
        slope_hash ? static_cast<const uint8_t*>(world->component(entity, slope_hash, &n)) : nullptr;
    if (slopes && n >= g_layout.sliding_angle + sizeof(float)) {
        float sliding = 0;
        std::memcpy(&sliding, slopes + g_layout.sliding_angle, sizeof sliding);
        if (std::isfinite(sliding) && sliding >= 0) degrees = std::clamp(sliding - kSlideMargin, 0.0, kSteepest);
    }
    return std::tan(degrees * 3.14159265358979323846 / 180);
}

bool landing_envelope(KilnEntity entity, LandingEnvelope* envelope) {
    if (!collider_config_hash || !collider_hash || !transform_hash) return false;
    uint32_t n = 0;
    const auto* config = static_cast<const uint8_t*>(world->template_component(entity, collider_config_hash, &n));
    if (!config || n < std::max(g_layout.step_voxels, g_layout.step_props) + sizeof(float)) return false;
    float width = 0, height = 0, step_voxels = 0, step_props = 0;
    std::memcpy(&width, config, sizeof width);
    std::memcpy(&height, config + 4, sizeof height);
    std::memcpy(&step_voxels, config + g_layout.step_voxels, sizeof step_voxels);
    std::memcpy(&step_props, config + g_layout.step_props, sizeof step_props);
    const auto* collider = static_cast<const uint8_t*>(world->component(entity, collider_hash, &n));
    if (!collider || n <= g_layout.collider_enabled || !collider[g_layout.collider_enabled]) return false;
    const auto* transform = static_cast<const uint8_t*>(world->component(entity, transform_hash, &n));
    if (!transform || n < g_layout.transform_scale + sizeof(FlightVector)) return false;
    FlightVector scale;
    std::memcpy(&scale, transform + g_layout.transform_scale, sizeof scale);
    if (!std::isfinite(width) || !std::isfinite(height) || !std::isfinite(scale.x) ||
        !std::isfinite(scale.y) || !std::isfinite(scale.z) || !(scale.x > 0 && scale.y > 0 && scale.z > 0))
        return false;
    // `width` is the whole width: the game halves it, and so does the rider rescue.
    const float radius = 0.5f * width * std::max(scale.x, scale.z);
    height *= scale.y;
    if (!(radius >= 0.025f && radius <= 8 && height >= 0.05f && height <= 14 && step_voxels >= 0 && step_voxels <= 8 &&
          step_props >= 0 && step_props <= 8))
        return false;
    *envelope = {radius, height, std::clamp(height * 0.35f, 0.35f, 1.0f), step_voxels, step_props, steepest_ground(entity)};
    return true;
}

// How a query's refusal reads as a landing answer: PENDING where asking again will tell.
uint32_t query_refusal(const KilnStr& reason) {
    const std::string_view text(reason.ptr ? reason.ptr : "", reason.len);
    for (const std::string_view busy : {"BudgetExceeded", "FrameBudget", "WorldNotReady", "WorldChanged", "ReentrantQuery",
                                        "ColliderWorldNotReady", "VoxelWorldNotReady", "VoxelWorldChanged"})
        if (text == busy) return KILN_LANDING_PENDING;
    return KILN_LANDING_NOT_LOADED;
}

// The first surface on the way down from `top` to `bottom` in the column of `at`.
uint32_t ray_down(KilnOwner owner, const KilnVec3& at, double top, double bottom, KilnVec3* surface) {
    KilnQueryRayRequest request{sizeof request, 0, {at.x, top, at.z}, {at.x, bottom, at.z}};
    KilnQueryRayResult answer{};
    answer.size = sizeof answer;
    if (queries->ray_voxels_by(owner, &request, &answer) != KILN_OK) return KILN_LANDING_PENDING;
    if (!answer.ok) return query_refusal(answer.reason);
    if (!answer.hit) return KILN_LANDING_NO_GROUND;
    if (!std::isfinite(answer.position.y)) return KILN_LANDING_NOT_LOADED;
    *surface = {at.x, answer.position.y, at.z};
    return KILN_LANDING_OK;
}

// The surface under `from`, at most `down` metres below it.
uint32_t surface_below(KilnOwner owner, const KilnVec3& from, double down, KilnVec3* surface) {
    return ray_down(owner, from, from.y + kAboveFloor, from.y - down, surface);
}

// Can the creature stand on `s`? The ground between the corners walkable, and no corner off that slope by more than it
// climbs anyway. *top: the highest ground under the footprint and half a metre round it, which the box over the site
// leaves out.
uint32_t check_stand(KilnOwner owner, const KilnVec3& s, const LandingEnvelope& shape, double* top) {
    const double r = shape.radius;
    const double reach = std::max<double>(shape.step_voxels, kCornerReach * r);
    double h[4];
    for (int i = 0; i < 4; ++i) {
        const KilnVec3 at{s.x + (i & 1 ? r : -r), s.y, s.z + (i & 2 ? r : -r)};
        KilnVec3 found{};
        const uint32_t answer =
            ray_down(owner, at, s.y + reach + kCornerRayMargin, s.y - reach - kCornerRayMargin, &found);
        if (answer == KILN_LANDING_NO_GROUND) return KILN_LANDING_UNEVEN;
        if (answer != KILN_LANDING_OK) return answer;
        if (std::abs(found.y - s.y) > reach + 1e-3) return KILN_LANDING_UNEVEN;
        h[i] = found.y;
    }
    // The rise from side to side is the flatter of the two edges: one block under one corner is no slope.
    const auto flatter = [](double a, double b) { return (a > 0) != (b > 0) ? 0.0 : std::abs(a) < std::abs(b) ? a : b; };
    const double x = flatter(h[1] - h[0], h[3] - h[2]) / (2 * r), z = flatter(h[2] - h[0], h[3] - h[1]) / (2 * r);
    if (std::hypot(x, z) > shape.slope + 1e-3) return KILN_LANDING_UNEVEN;
    // Under a wide body the reach alone would let a wall or a pit of metres through.
    const double climbs = std::max<double>(shape.step_voxels, kVoxelCell) + 1e-3;
    for (int i = 0; i < 4; ++i)
        if (std::abs(h[i] - (s.y + (i & 1 ? r : -r) * x + (i & 2 ? r : -r) * z)) > climbs) return KILN_LANDING_UNEVEN;
    *top = std::max({h[0], h[1], h[2], h[3], s.y + (std::abs(x) + std::abs(z)) * (r + kVoxelCell)});
    return KILN_LANDING_OK;
}

// *unchecked: the host can't read water here.
uint32_t water_at(KilnOwner owner, const KilnVec3& surface, bool* unchecked) {
    *unchecked = true;
    if (queries->header.size < offsetof(KilnQueriesApi, water) + sizeof(queries->water) || !queries->water)
        return KILN_LANDING_OK;
    const KilnQueryWaterRequest request{sizeof request, 0, {surface.x, surface.y + 0.1, surface.z}, 0};
    KilnQueryWaterResult answer{};
    answer.size = sizeof answer;
    const auto rc = queries->water(owner, &request, &answer);
    if (rc == KILN_ERR_UNAVAILABLE) return KILN_LANDING_OK;
    if (rc != KILN_OK) return KILN_LANDING_PENDING;
    if (!answer.ok) return query_refusal(answer.reason);
    *unchecked = false;
    return answer.wet ? KILN_LANDING_WATER : KILN_LANDING_OK;
}

// What every touchdown needs: ground, and no water on it. `from` is on the surface or above it.
uint32_t check_ground(KilnOwner owner, const KilnVec3& from, double down, Look* look) {
    look->at = from;
    KilnVec3 surface{};
    uint32_t answer = surface_below(owner, from, down, &surface);
    if (answer != KILN_LANDING_OK) return answer;
    if (from.y - surface.y > kReachDown) return KILN_LANDING_NO_GROUND;
    look->surface = surface;
    look->has_surface = true;
    if (surface.y > from.y + 0.02) return KILN_LANDING_UNEVEN;
    return water_at(owner, surface, &look->water_unchecked);
}

// The ground one step ahead of a run (`dt` seconds): uphill it is above the feet, so the ray starts higher.
uint32_t check_ahead(KilnOwner owner, const KilnVec3& p, const FlightVector& v, float dt, double down, Look* look) {
    const double lift = 1 + 2 * std::hypot(v.x, v.z) * dt;
    const KilnVec3 from{p.x + v.x * dt, p.y + lift, p.z + v.z * dt};
    look->at = from;
    KilnVec3 surface{};
    const uint32_t answer = surface_below(owner, from, lift + down, &surface);
    if (answer != KILN_LANDING_OK) return answer;
    look->surface = surface;
    look->has_surface = true;
    return water_at(owner, surface, &look->water_unchecked);
}

// The velocity of a ground order in this step, from where the body is: the order's way over the ground, and up or down
// to the ground under and ahead of it. It stops at a drop, a wall or a slope too steep and deep water, and stands
// where the ground can't be read. High over deep water it goes on at its height, and comes down past it. Terrain and
// player buildings; what else is in the way, the body's collision meets.
FlightVector walk_velocity(Flight& f, double seconds) {
    const KilnEntity entity = f.authority.body.entity;
    f.walk = KILN_FLIGHT_WALK_UNKNOWN;
    KilnVec3 p{};
    if (!(seconds > 0) || !position_of(entity, p)) return {};
    // A body without a readable shape counts as a player's.
    LandingEnvelope shape{0.5f, 1.8f, 0.63f, 0.5f, 0.35f, steepest_ground(entity)};
    landing_envelope(entity, &shape);
    const double step_up = std::max<double>(shape.step_voxels, kVoxelCell);
    // The first surface from `top` down to `bottom` in the column of (x, z). A `top` inside something reads as `top`.
    const auto surface = [&](double x, double z, double top, double bottom, double* y) {
        KilnVec3 found{};
        const uint32_t answer = ray_down(f.owner, {x, top, z}, top, bottom, &found);
        if (answer == KILN_LANDING_OK) *y = found.y;
        return answer;
    };
    double below = 0;
    if (f.ground == KILN_FLIGHT_GROUND_FOUND) below = p.y - f.height;
    else if (surface(p.x, p.z, p.y + step_up, p.y - kGroundRayNear, &below) != KILN_LANDING_OK) return {};
    const double speed = std::hypot(f.order.x, f.order.z);
    const double front = shape.radius + speed * seconds + kWalkGap;  // where the step takes the body's front
    // It rides as high as its front needs: on a slope or on stairs well above the ground under its middle. Only above
    // the most that can be is it in the air.
    const double most = below + step_up + shape.slope * front + kWalkGap;
    const bool high = p.y > most;
    uint32_t state = high ? KILN_FLIGHT_WALK_COMING_DOWN : KILN_FLIGHT_WALK_ON_GROUND;
    double rest = below + kWalkGap;
    // Water is deep from here up over its ground (water_at adds 0.1).
    const double deep = std::max(kWalkWater, shape.height / 3.0) - 0.1;
    bool over_deep = false;  // it keeps its height: under it is water it can't walk in
    if (high) {
        bool unchecked = false;
        const uint32_t under = water_at(f.owner, {p.x, below + deep, p.z}, &unchecked);
        if (under == KILN_LANDING_WATER) {
            over_deep = water_at(f.owner, p, &unchecked) != KILN_LANDING_WATER;  // in it already: down to its ground
        } else if (under != KILN_LANDING_OK) {
            return {};
        }
    }
    if (speed > kNoWay) {
        const double dx = f.order.x / speed, dz = f.order.z / speed;
        const double far = std::max(front, kWalkAhead + speed * seconds + kWalkGap);
        if (high) {
            // In the air only what reaches up past the feet by more than it steps stops it.
            double y = 0;
            const uint32_t answer =
                surface(p.x + dx * front, p.z + dz * front, p.y + step_up, p.y - step_up, &y);
            if (answer == KILN_LANDING_OK) {
                if (y >= p.y + step_up - 1e-3) state = KILN_FLIGHT_WALK_STEEP;
            } else if (answer != KILN_LANDING_NO_GROUND) {
                state = KILN_FLIGHT_WALK_UNKNOWN;
            }
        } else {
            double at[kWalkLooks]{};
            int looks = 0;
            const int parts = std::clamp(static_cast<int>(std::ceil(std::min<double>(front / kWalkAhead, kWalkLooks))), 1,
                                         far > front ? kWalkLooks - 1 : kWalkLooks);
            for (int i = 1; i <= parts; ++i) at[looks++] = front * i / parts;
            if (far > front) at[looks++] = far;
            // Each look against the one before (a wall, an edge) and against the ground under the body (a slope steeper
            // than it stands on).
            double last = below, last_at = 0;
            for (int i = 0; i < looks && state == KILN_FLIGHT_WALK_ON_GROUND; ++i) {
                const double d = at[i], allowed = step_up + shape.slope * (d - last_at),
                             all = step_up + shape.slope * d;
                double y = 0;
                const uint32_t answer = surface(p.x + dx * d, p.z + dz * d, last + allowed + kCornerRayMargin,
                                                last - allowed - kCornerRayMargin, &y);
                if (answer == KILN_LANDING_NO_GROUND) state = KILN_FLIGHT_WALK_LEDGE;
                else if (answer != KILN_LANDING_OK) state = KILN_FLIGHT_WALK_UNKNOWN;
                else if (y - last > allowed || y - below > all) state = KILN_FLIGHT_WALK_STEEP;
                else if (below - y > all) state = KILN_FLIGHT_WALK_LEDGE;
                else {
                    if (d <= front) rest = std::max(rest, y + kWalkGap);  // it rides as high as its front needs
                    last = y, last_at = d;
                }
            }
            if (state == KILN_FLIGHT_WALK_ON_GROUND) {
                // Deep water ahead stops it, unless it already stands as deep: then it may walk out.
                bool unchecked = false;
                const uint32_t ahead =
                    water_at(f.owner, {p.x + dx * last_at, last + deep, p.z + dz * last_at}, &unchecked);
                if (ahead == KILN_LANDING_WATER) {
                    if (water_at(f.owner, {p.x, below + deep, p.z}, &unchecked) != KILN_LANDING_WATER)
                        state = KILN_FLIGHT_WALK_WATER;
                } else if (ahead != KILN_LANDING_OK) {
                    state = KILN_FLIGHT_WALK_UNKNOWN;
                }
            }
        }
    }
    if (state == KILN_FLIGHT_WALK_UNKNOWN) return {};
    const bool stopped = state == KILN_FLIGHT_WALK_LEDGE || state == KILN_FLIGHT_WALK_STEEP ||
                         state == KILN_FLIGHT_WALK_WATER;
    FlightVector v{stopped ? 0 : f.order.x, 0, stopped ? 0 : f.order.z};
    if (stopped || speed <= kNoWay) {
        // Standing, it keeps the height it came there with: lower, its front would be pressed into the slope.
        const bool there = f.walked && std::hypot(f.stand.x - p.x, f.stand.z - p.z) < kWalkStand;
        rest = there ? std::clamp(f.stand.y, below + kWalkGap, most) : below + kWalkGap;
    } else if (!high) {
        f.walked = true;
        f.stand = {p.x + v.x * seconds, rest, p.z + v.z * seconds};
    }
    if (state == KILN_FLIGHT_WALK_ON_GROUND && p.y - rest > step_up + kWalkGap) state = KILN_FLIGHT_WALK_COMING_DOWN;
    // Up or down to where it rides, no faster than it climbs or goes.
    const double limit = std::max<double>(f.tuning.climb_mps, speed), away = over_deep ? 0 : rest - p.y;
    if (std::abs(away) >= 0.02) v.y = static_cast<float>(std::clamp(away / seconds, -limit, limit));
    f.walk = state;
    return v;
}

bool KILN_CALL attachment_seen(uint32_t phase, const KilnAttachmentState* state, void*) {
    if (!state) return true;
    if (phase == KILN_ATTACH_ATTACHED || phase == KILN_ATTACH_UPDATED)
        attached[state->handle] = {state->relation.parent.entity, state->relation.child.entity};
    else if (phase == KILN_ATTACH_FINAL_END)
        attached.erase(state->handle);
    return true;
}

void watch_attachments() {
    if (attach_watch || !g_api->service) return;
    const auto* table = static_cast<const KilnAttachmentsApi*>(
        g_api->service(str(KILN_ATTACHMENTS_SERVICE), KILN_ATTACHMENTS_VERSION));
    if (!table || table->header.size < offsetof(KilnAttachmentsApi, watch) + sizeof(table->watch) || !table->watch) return;
    if (table->watch(g_owner, &attachment_seen, nullptr, &attach_watch) != KILN_OK) attach_watch = 0;
}

// The body and everything that hangs on it, a rider first of all: none of that stands in its way. The query takes nine.
uint32_t own_bodies(KilnEntity body, KilnEntity (&out)[9]) {
    uint32_t n = 1;
    out[0] = body;
    for (uint32_t i = 0; i < n; ++i)
        for (const auto& [handle, relation] : attached)
            if (relation.first == out[i] && n < 9 && std::find(out, out + n, relation.second) == out + n)
                out[n++] = relation.second;
    return n;
}

// The body's box over the surface is free of voxels and of known shapes. It starts above the ground up to `ground_top`
// and above what the body steps over.
uint32_t check_volume(KilnOwner owner, KilnEntity body, const KilnVec3& s, const LandingEnvelope& shape,
                      double ground_top) {
    const double bottom =
        std::ceil(std::max(ground_top, s.y + shape.step_props) / kVoxelCell) * kVoxelCell + kVoxelFloorGap;
    const double top = std::max(s.y + shape.height + shape.release, bottom + kVoxelCell);
    KilnQueryEntityRequest volume{};
    volume.size = sizeof volume;
    volume.shape = KILN_QUERY_SHAPE_BOX;
    volume.center = {s.x, (bottom + top) * 0.5, s.z};
    volume.half_extents = {shape.radius, (top - bottom) * 0.5, shape.radius};
    KilnEntity own[9];
    const uint32_t count = own_bodies(body, own);
    KilnQueryEntityResult answer{};
    answer.size = sizeof answer;
    if (queries->placement_volume_by(owner, 0, &volume, own, count, 3, &answer) != KILN_OK) return KILN_LANDING_PENDING;
    if (answer.total) return KILN_LANDING_BLOCKED;
    if (answer.ok) return answer.written == 3 ? KILN_LANDING_OK : KILN_LANDING_NOT_LOADED;
    // The game's shape registration isn't proven, so "nothing known in the way" is as good as the answer gets; the
    // rider recovery takes it the same way (world/rider_landing.cpp). Residency and the voxels are proven here.
    const std::string_view reason(answer.reason.ptr ? answer.reason.ptr : "", answer.reason.len);
    if ((answer.written & 1u) && reason == "ColliderRegistrationUnverified") return KILN_LANDING_OK;
    // A partly filled cell was read: something is there.
    return reason == "VoxelVolumeUncertain" ? uint32_t{KILN_LANDING_BLOCKED} : query_refusal(answer.reason);
}

// What only a landing that stands still asks: can the creature stand there, and is the space for it free.
uint32_t check_space(KilnOwner owner, KilnEntity body, const KilnVec3& s, const LandingEnvelope& shape) {
    double top = 0;
    const uint32_t answer = check_stand(owner, s, shape, &top);
    return answer == KILN_LANDING_OK ? check_volume(owner, body, s, shape, top) : answer;
}

// Check the destination during approach. Root motion can move the body off the chosen centre: within 0.3 m the body's
// own column is the site, and its height follows the ground there. A free box holds for six steps of the approach, and
// for as long as a look does while other bodies have the query (it answers one call a step); a blocked one is asked
// again.
uint32_t landing_supported(Flight& f, const LandingEnvelope& shape, const KilnVec3& current) {
    if (!landing_ready) return KILN_LANDING_UNAVAILABLE;
    auto& land = f.landing;
    KilnVec3 s = land.site;
    const bool over = std::hypot(s.x - current.x, s.z - current.z) <= 0.3;
    const double reach = over ? std::max<double>(shape.step_voxels, kCornerReach * shape.radius) : 0;
    if (over) {
        s.x = current.x;
        s.z = current.z;
    }
    KilnVec3 middle{};
    uint32_t answer = ray_down(f.owner, s, s.y + std::max(reach, kAboveFloor), s.y - std::max(reach, kSupportDepth), &middle);
    if (answer == KILN_LANDING_NO_GROUND) return KILN_LANDING_UNEVEN;
    if (answer != KILN_LANDING_OK) return answer;
    if (over)
        s.y = land.site.y = middle.y;
    else if (middle.y > s.y + 0.02 || middle.y < s.y - kSupportDepth)
        return KILN_LANDING_UNEVEN;
    double top = 0;
    answer = check_stand(f.owner, s, shape, &top);
    if (answer != KILN_LANDING_OK) return answer;
    if (land.clear_step && step - land.clear_step < kLookEvery) return KILN_LANDING_OK;
    answer = land.box_turn == step ? check_volume(f.owner, f.authority.body.entity, s, shape, top)
                                   : uint32_t{KILN_LANDING_PENDING};
    if (answer != KILN_LANDING_PENDING) land.clear_step = answer == KILN_LANDING_OK ? step : 0;
    else if (land.clear_step && step - land.clear_step <= kLookFresh) return KILN_LANDING_OK;
    return answer;
}

// Whose look is next: a place that hasn't had its look first, then the body that waited longest, so that each gets its turn
// however many fly; of two alike the lower one. Each at most every sixth step. With flights_mu held.
Flight* next_look(bool* at_site) {
    Flight* next = nullptr;
    std::tuple<bool, uint64_t, float> best{};
    for (auto& [entity, f] : flights) {
        if (!f.answers || (f.phase != FlightPhase::Airborne && !over(f)) || (f.looked && step - f.looked < kLookEvery)) continue;
        uint64_t flags = 0;
        if ((f.passive || over(f)) && !(actor_flags(entity, &flags) && (flags & kFlying))) continue;
        const bool site = f.asked && step - f.asked <= kLookFresh;
        const bool found = f.ground == KILN_FLIGHT_GROUND_FOUND;
        const bool below = f.ground == KILN_FLIGHT_GROUND_UNKNOWN || (found && f.height <= kLookBelow);
        if (!site && !below) continue;
        const bool take_site = site && (f.chosen_new || !below || f.chosen.step <= f.below.step);
        const std::tuple<bool, uint64_t, float> rank{f.looked && !(take_site && f.chosen_new), f.looked,
                                                     found ? f.height : kLookBelow};
        if (!next || rank < best) next = &f, *at_site = take_site, best = rank;
    }
    return next;
}

// Which landing body asks for its box in this step: of those whose answer is old, the one that waited longest. While a
// look waits, every second step is left to it. With flights_mu held.
void next_box() {
    bool site = false;
    if (step - box_step < 2 && next_look(&site)) return;
    Landing* next = nullptr;
    for (auto& [entity, f] : flights) {
        auto& land = f.landing;
        if (!land.active || land.running || land.stop_sent || (land.clear_step && step - land.clear_step < kLookEvery)) continue;
        if (!next || land.box_turn < next->box_turn) next = &land;
    }
    if (next) next->box_turn = box_step = step;
}

// "Can I land here" is prepared, not asked.
void look(Flight& f, bool site) {
    const KilnEntity entity = f.authority.body.entity;
    if (site) f.chosen_new = false;
    // Without an answer it comes back in two steps: soon, and never holding the one look a step for itself.
    f.looked = step - kLookEvery + 2;
    KilnVec3 p{};
    if (!position_of(entity, p)) return;
    LandingEnvelope shape{};
    Look now{};
    if (!landing_envelope(entity, &shape)) {
        now.at = site ? f.chosen_at : p;
        now.ground = KILN_LANDING_UNAVAILABLE;
    } else {
        now.ground = check_ground(f.owner, site ? f.chosen_at : p, site ? kSupportDepth : kReachDown + 0.5, &now);
    }
    if (now.ground == KILN_LANDING_PENDING) return;
    if (now.ground == KILN_LANDING_OK) {
        now.volume = check_space(f.owner, entity, now.surface, shape);
        if (now.volume == KILN_LANDING_PENDING) return;
    }
    now.step = step;
    (site ? f.chosen : f.below) = now;
    f.looked = step;
}

// One body a step, and none in a step in which a landing asks: the volume query answers one call. With flights_mu held.
void look_once() {
    if (!landing_ready || box_step == step) return;
    bool site = false;
    if (Flight* next = next_look(&site)) look(*next, site);
}

// A body with a touchdown sequence stands still while it plays: it can't keep its way through it.
bool has_touchdown_sequence(KilnEntity entity) {
    uint32_t n = 0;
    const auto* config = static_cast<const uint8_t*>(world->template_component(entity, flying_hash, &n));
    return !config || n < kStopSequence + 16 ||
           std::any_of(config + kStopSequence, config + kStopSequence + 16, [](uint8_t b) { return b != 0; });
}

// Where a landing at a chosen place can go at all: near enough, and not out where the edge rule stops the body.
bool in_reach(const KilnVec3& site, const KilnVec3& p) {
    constexpr double kArrives = 0.1;  // the approach ends this near
    const auto stopped = [](double to, double from, double low, double high) {
        return to > std::max(from, high) + kArrives || to < std::min(from, low) - kArrives;
    };
    return std::hypot(site.x - p.x, site.z - p.z) <= kReachSide && p.y > site.y && p.y - site.y <= kReachDown &&
           !(edge.known && (stopped(site.x, p.x, edge.min_x, edge.max_x) || stopped(site.z, p.z, edge.min_z, edge.max_z)));
}

// What can be said at once, without a look; OK: nothing speaks against it yet.
uint32_t quick_refusal(const Flight& f, bool flying, uint32_t style, const KilnVec3* site) {
    const KilnEntity entity = f.authority.body.entity;
    if (!flying || (f.phase != FlightPhase::Airborne && !over(f))) return KILN_LANDING_NOT_FLYING;
    if (style == KILN_LAND_RUNNING && (!run_available || has_touchdown_sequence(entity))) return KILN_LANDING_UNAVAILABLE;
    if (f.waits) return KILN_LANDING_PENDING;  // the ground there isn't loaded, so there is nothing to say yet
    KilnVec3 p{};
    if (site) return position_of(entity, p) && !in_reach(*site, p) ? KILN_LANDING_TOO_FAR : KILN_LANDING_OK;
    return f.ground == KILN_FLIGHT_GROUND_NONE || (f.ground == KILN_FLIGHT_GROUND_FOUND && f.height > kReachDown)
               ? KILN_LANDING_NO_GROUND : KILN_LANDING_OK;
}

void write_look(const Look& seen, uint32_t style, KilnLandingCheck* out) {
    out->refusal = seen.ground != KILN_LANDING_OK || style == KILN_LAND_RUNNING ? seen.ground : seen.volume;
    out->step = seen.step;
    if (seen.has_surface) out->flags |= KILN_LANDING_CHECK_SITE, out->site = seen.surface;
    if (out->refusal == KILN_LANDING_OK && seen.water_unchecked) out->flags |= KILN_LANDING_CHECK_WATER_NOT_CHECKED;
}

bool engine_lands(const Flight& f);

// A drop asks only whether the engine flies the body: it takes over a landing that hasn't come to the engine yet, and a body
// whose flight ended by itself in the air. The game holds a body that isn't ready where it is, so that one is asked again.
uint32_t drop_refusal(const Flight& f, bool flying) {
    if (!flying || !(f.phase == FlightPhase::Airborne || f.phase == FlightPhase::LostAuthority || over(f) ||
                     (f.phase == FlightPhase::Landing && !engine_lands(f)))) return KILN_LANDING_NOT_FLYING;
    uint64_t flags = 0;
    bool action = false;
    const Body body = read_body(f.authority.body.entity, &flags, &action);
    return body == Body::Ready ? KILN_LANDING_OK : body == Body::NotReady ? KILN_LANDING_PENDING : KILN_LANDING_NOT_FLYING;
}

void drop_answer(const Flight& f, bool flying, KilnLandingCheck* out) {
    *out = KilnLandingCheck{sizeof *out, drop_refusal(f, flying), 0, 0, {}, step};
    if (out->refusal == KILN_LANDING_OK) out->flags = KILN_LANDING_CHECK_WATER_NOT_CHECKED;
}

// The newest answer, without a query of its own: what is known at once, else the last look while it is fresh.
void landing_answer(const Flight& f, bool flying, uint32_t style, const KilnVec3* site, KilnLandingCheck* out) {
    *out = KilnLandingCheck{sizeof *out, quick_refusal(f, flying, style, site), 0, 0, {}, step};
    if (out->refusal != KILN_LANDING_OK) return;
    const Look& seen = site ? f.chosen : f.below;
    KilnVec3 p{};
    // Right below is only the place last looked at while the body is still near it.
    if (!seen.step || step - seen.step > kLookFresh ||
        (!site && (!position_of(f.authority.body.entity, p) || std::hypot(seen.at.x - p.x, seen.at.z - p.z) > kReachSide))) {
        out->refusal = KILN_LANDING_PENDING;
        out->step = 0;
        return;
    }
    write_look(seen, style, out);
}

// Once the stop event is sent, or on its way in this step, the touchdown is the engine's.
bool engine_lands(const Flight& f) {
    return f.landing.stop_sent || std::any_of(frames.begin(), frames.end(), [&](const Frame& frame) {
        return frame.stop && frame.authority.body.entity == f.authority.body.entity;
    });
}

void abandon_landing(Flight& f, uint32_t why) {
    f.landing.active = false;
    f.landing.aborted = true;
    f.landing.stop_sent = false;
    f.landing.stop_sent_ns = 0;
    f.broken = why;
    f.move = {};
    f.command_step = 0;
}

// Broken off on purpose: the body flies on.
void call_off_landing(Flight& f) {
    abandon_landing(f, KILN_LANDING_PENDING);
    f.landing.aborted = false;
    f.phase = FlightPhase::Airborne;
}

bool near_landing(const Landing& landing, const KilnVec3& current, double radius = 0.2) {
    return std::hypot(landing.site.x - current.x, landing.site.z - current.z) <= radius;
}

Edge world_edge() {
    KilnQueryPlayableBounds box{};
    box.size = sizeof box;
    if (queries->header.size < offsetof(KilnQueriesApi, playable_bounds) + sizeof(queries->playable_bounds) ||
        !queries->playable_bounds || queries->playable_bounds(&box) != KILN_OK || !box.ok) return {};
    return {true, box.min.x + kEdgeMargin, box.max.x - kEdgeMargin, box.min.z + kEdgeMargin, box.max.z - kEdgeMargin};
}

// One axis of a velocity: towards a line no faster than reaches it in one step, and past it not at all.
float short_of(float v, double at, double low, double high) {
    if (v > 0) return std::min(v, static_cast<float>(std::max(0.0, high - at) / kEdgeStep));
    if (v < 0) return std::max(v, -static_cast<float>(std::max(0.0, at - low) / kEdgeStep));
    return v;
}

// Cuts only the speed towards a side of the world, so the body slides along it as along a wall.
void hold_inside(KilnEntity entity, FlightVector& v) {
    KilnVec3 p{};
    if (!edge.known || !position_of(entity, p)) return;
    v.x = short_of(v.x, p.x, edge.min_x, edge.max_x);
    v.z = short_of(v.z, p.z, edge.min_z, edge.max_z);
}

// The velocity of an order that names a place: the way there from where the ordered point is now, over the time the
// engine moves the body in this step. That point is the feet, or the order's pivot. No velocity where nothing is read.
void aim_at_place(Flight& f, double seconds) {
    const KilnEntity entity = f.authority.body.entity;
    KilnVec3 p{};
    f.order = {};
    if (!(seconds > 0) || !position_of(entity, p)) return;
    if (f.pivoted) {
        float is[4]{0, 0, 0, 1};  // upright where the rotation can't be read
        attitude_read(entity, is);
        if (!unit_rotation(is)) return;
        const FlightVector at = rotated(is, f.pivot);
        p = {p.x + at.x, p.y + at.y, p.z + at.z};
    }
    const double x = f.place.x - p.x, y = f.keep_down ? 0 : f.place.y - p.y, z = f.place.z - p.z;
    const double away = std::hypot(x, y, z);
    double per = 1 / seconds;
    if (f.place_mps > 0 && away * per > f.place_mps) per = f.place_mps / away;
    if (!(away * per < std::numeric_limits<float>::max())) return;  // a place no velocity reaches
    f.order = {static_cast<float>(x * per), static_cast<float>(y * per), static_cast<float>(z * per)};
}

struct LandingTick {
    FlightVector move;
    bool stop;
};

// The mod wants the flight over here, whatever is below: the stop goes out at once, and what the body does then is the
// engine's. That leaves flight only when the running action is over, and in a stagger it misses the event: so it is asked
// again until the body is out of flight. One that never leaves without an action to wait for flies on.
LandingTick update_drop(Flight& f, uint64_t sim_ns, bool flying, bool down, bool action) {
    auto& land = f.landing;
    if (!flying) {
        land.active = land.stop_sent = false;
        f.phase = down ? FlightPhase::Grounded : FlightPhase::Falling;
        return {};
    }
    f.phase = FlightPhase::Landing;
    if (action) land.last_safe = sim_ns;
    if (sim_ns >= land.last_safe && sim_ns - land.last_safe >= kRunPatience) {
        abandon_landing(f, KILN_LANDING_UNAVAILABLE);
        f.phase = FlightPhase::Airborne;
        return {};
    }
    return {{}, !land.stop_sent || (sim_ns >= land.stop_sent_ns && sim_ns - land.stop_sent_ns >= kTakeoffRetryNs)};
}

// A landing at a run: the body keeps its way and goes over into a run when its feet reach the ground. No approach and no
// box check, since it already flies through the space it lands in, and no rule on the ground's shape: the engine moves it
// with collision and decides what happens on contact. One step ahead only water and missing ground break it off.
LandingTick update_running(Flight& f, uint64_t sim_ns, bool flying, bool grounded, bool action, float dt,
                           const FlightVector& actual) {
    auto& land = f.landing;
    const KilnEntity entity = f.authority.body.entity;
    f.phase = FlightPhase::Landing;
    if (!flying) {
        if (!land.stop_sent) {
            abandon_landing(f, KILN_LANDING_NOT_FLYING);
            f.phase = grounded ? FlightPhase::Grounded : FlightPhase::Falling;
        } else if (grounded) {
            land.active = land.stop_sent = false;
            f.phase = FlightPhase::Grounded;
        } else if (sim_ns >= land.stop_sent_ns && sim_ns - land.stop_sent_ns >= 2 * kRunPatience) {
            abandon_landing(f, KILN_LANDING_NO_GROUND);  // down a shaft: that is a fall
            f.phase = FlightPhase::Falling;
        }
        return {};  // the ground gone after the stop: it falls on, still landing, until it touches
    }
    // An action on the body holds the engine in leaving flight; the orders go on counting there.
    const uint64_t since = land.stop_sent ? land.stop_sent_ns : land.started;
    if (!(land.stop_sent && action) && sim_ns >= since && sim_ns - since >= kRunPatience) {
        abandon_landing(f, KILN_LANDING_NO_GROUND);
        f.phase = FlightPhase::Airborne;
        return {};
    }
    if (land.stop_sent) return {};
    KilnVec3 p{};
    const bool placed = position_of(entity, p);
    // What the last step ordered down and what came of it. The game moves a body by the length of a step, up to a limit.
    // Of the last step's length and this one's the shorter counts, so a step cut short never looks like ground.
    const double given = double{f.velocity.y} + f.ran.turn.y;  // a turn about a point lifts and sinks the feet too
    const double down = -given * std::min({land.was_dt, dt, static_cast<float>(kEdgeStep)});
    const bool carried = placed && land.was_dt > 0 && given < -kRunDown && f.order.y < -kRunDown &&
                         land.was_y - p.y < kRunCarried * down;
    land.was_y = p.y;
    land.was_dt = placed ? dt : 0;
    land.fall = 0;
    // A ground order says nothing about height: the landing sinks it as one without an order.
    const bool ordered = f.velocity_order && !f.keep_down && current_ground_command(f.command_step, step);
    if (f.ground == KILN_FLIGHT_GROUND_FOUND && placed) {
        if (f.height <= kRunCheckHeight) {
            Look ahead{};
            // As far as the game moves a body in one step, however long the step was.
            const float reach = std::min(dt, static_cast<float>(kEdgeStep));
            const uint32_t answer = check_ahead(f.owner, p, actual, reach, kRunCheckHeight + kSupportDepth, &ahead);
            if (answer == KILN_LANDING_WATER || answer == KILN_LANDING_NO_GROUND) {
                abandon_landing(f, answer);
                f.phase = FlightPhase::Airborne;
                return {};
            }
        }
        // Without an order it sinks towards the ground ahead: downhill the fall of the ground over a metre is added,
        // or it would never touch.
        const double speed = std::hypot(actual.x, actual.z), under = p.y - f.height;
        if (!ordered && speed > 0.5) {
            const KilnVec3 metre{p.x + actual.x / speed, p.y, p.z + actual.z / speed};
            KilnVec3 ground{};
            if (ray_down(f.owner, metre, p.y + 1, under - 2, &ground) == KILN_LANDING_OK && ground.y < under)
                land.fall = static_cast<float>(speed * (under - ground.y));
        }
    }
    float distance = 0;
    const bool skims = collider_distance(entity, &distance) && distance <= kRunSkim;
    if (!skims) land.skim = 0;
    else if (!ordered || carried) ++land.skim;
    return {{}, skims && (distance <= kRunContact || land.skim >= kRunSkimSteps)};
}

LandingTick update_landing(Flight& f, uint64_t sim_ns, bool flying, bool grounded, bool action, float dt,
                           const FlightVector& actual) {
    auto& land = f.landing;
    if (land.drop) return update_drop(f, sim_ns, flying, grounded, action);
    if (land.running) return update_running(f, sim_ns, flying, grounded, action, dt, actual);
    LandingEnvelope shape{};
    KilnVec3 p{};
    const bool has_shape = landing_envelope(f.authority.body.entity, &shape) &&
                           position_of(f.authority.body.entity, p);
    f.phase = FlightPhase::Landing;
    if (land.stop_sent) {
        // Once the engine stands the landing is done, wherever root motion or a slope left the body.
        if (!flying && grounded && !action) {
            land.active = false;
            land.stop_sent = false;
            land.stop_sent_ns = 0;
            f.phase = FlightPhase::Grounded;
        } else {
            const uint64_t stop_timeout = (flying && !action) ? (2 * kSecond) : (5 * kSecond);
            if (sim_ns >= land.stop_sent_ns && sim_ns - land.stop_sent_ns >= stop_timeout) {
                abandon_landing(f, land.why != KILN_LANDING_PENDING ? land.why : uint32_t{KILN_LANDING_NO_GROUND});
                // A stuck touchdown clip still owns root motion. Never resume
                // velocity writes merely because its time budget ran out.
                f.phase = flying && !action ? FlightPhase::Airborne
                          : !flying && !grounded ? FlightPhase::Falling
                                                 : FlightPhase::TimedOut;
            }
        }
        return {};
    }
    const bool too_long = sim_ns >= land.started && sim_ns - land.started >= 30 * kSecond;
    // It looks again before it gives up: one long server step alone breaks nothing off.
    uint32_t answer = KILN_LANDING_PENDING;
    float height = 0;
    if (flying && !too_long && !action) {
        answer = has_shape ? landing_supported(f, shape, p) : uint32_t{KILN_LANDING_UNAVAILABLE};
        height = static_cast<float>(p.y - land.site.y);
        // The chosen floor and the first surface in the body's own column must agree once it is over the site.
        if (answer == KILN_LANDING_OK && near_landing(land, p) &&
            (f.clearance < 0 || std::abs(height - f.clearance) > 0.35f)) answer = KILN_LANDING_UNEVEN;
        if (answer == KILN_LANDING_OK) land.last_safe = sim_ns;
        if (answer != KILN_LANDING_PENDING) land.why = answer == KILN_LANDING_OK ? uint32_t{KILN_LANDING_PENDING} : answer;
    }
    if (!flying || too_long || (sim_ns >= land.last_safe && sim_ns - land.last_safe >= 2 * kSecond)) {
        abandon_landing(f, !flying ? uint32_t{KILN_LANDING_NOT_FLYING}
                           : land.why != KILN_LANDING_PENDING ? land.why
                           : too_long ? uint32_t{KILN_LANDING_TOO_FAR} : uint32_t{KILN_LANDING_BLOCKED});
        f.phase = flying ? FlightPhase::Airborne : FlightPhase::Falling;
        return {};
    }
    if (answer != KILN_LANDING_OK) return {};
    const auto approach = land_approach(static_cast<float>(land.site.x - p.x), height,
                                       static_cast<float>(land.site.z - p.z), actual, shape.release, f.tuning.climb_mps);
    bool stop = approach.stop && f.clearance >= 0 && f.clearance <= shape.release;
    // Contact is a touchdown too: a slow body resting on something low over the site never gets nearer the earth.
    float distance = 0;
    stop |= near_landing(land, p, 0.3) && collider_distance(f.authority.body.entity, &distance) &&
            distance <= kRunContact && std::hypot(actual.x, actual.y, actual.z) <= 0.35f;
    return {approach.move, stop};
}

struct RegisterWrite {
    KilnXmm& xy;
    uint64_t& z;
    const Frame& frame;
};

bool apply_velocity(void* data) {
    auto& write = *static_cast<RegisterWrite*>(data);
    if (!available() || world_stopping(write.frame.authority.body.world_epoch) ||
        std::atomic_ref(write.frame.stop_enqueued).load(std::memory_order_acquire)) return false;
    const auto& v = write.frame.velocity;
    std::memcpy(write.xy.bytes, &v.x, sizeof v.x);
    std::memcpy(write.xy.bytes + 4, &v.y, sizeof v.y);
    // The engine's store reads EBX; leave the register's upper word alone for the continuation.
    write.z = (write.z & ~uintptr_t{0xffffffffu}) | std::bit_cast<uint32_t>(v.z);
    return true;
}

template <typename Event>
void velocity_store(Event& event, FlightStore store) {
    if (!frame_ready.load(std::memory_order_acquire) || !available() || !event.iterator || !event.destination) return;
    const uintptr_t storage = server_storage.load(std::memory_order_acquire);
    if (!storage) return;
    const auto ctx = *static_cast<const uintptr_t*>(event.iterator);
    const uintptr_t job = ctx ? *reinterpret_cast<const uintptr_t*>(ctx) : 0;
    // The first job member is the world identity also used by kiln.world's own program.
    // The separate world/job.storage member is an accessor for ReadOther and WriteOther.
    if (!job || *reinterpret_cast<const uintptr_t*>(job) != storage) return;
    KilnEntity entity = 0;
    const auto eid_call = kiln::gate::functions::world::currentEntityId::call(g_owner, reinterpret_cast<void*>(ctx), &entity);
    if (!eid_call.ok() || !eid_call.value || !entity) return;
    const bool allow_ridden = player_flight_allowed();
    for (const auto& f : frames) {
        if (!f.flying || f.authority.body.entity != entity || (store == ActiveStore && !f.allow_active_store)) continue;
        RegisterWrite write{event.velocityXY, event.velocityZ, f};
        if (g_broker->with_flight_authority(f.owner, f.authority.lease, f.authority.body, f.authority.transition_sequence,
                                            allow_ridden, &apply_velocity, &write)) {
            std::atomic_ref(f.stores_observed).fetch_or(store, std::memory_order_relaxed);
            contact_moves(entity, f.velocity, f.turn);
        }
        break;
    }
}

void active_velocity_store(ActiveTap::ModifyEvent& event) { velocity_store(event, ActiveStore); }
void neutral_velocity_store(NeutralTap::ModifyEvent& event) { velocity_store(event, NeutralStore); }

// Either tap can be disabled on a job worker. Stop using the pair immediately.
// The next server Pre owns the flight map and capability reports.
void store_disabled(KilnHandle) {
    stores_faulted.store(true, std::memory_order_release);
    frame_ready.store(false, std::memory_order_release);
    server_storage.store(0, std::memory_order_release);
}

struct InputWrite {
    uint8_t* data;
    uint32_t size;
    const Frame& frame;
};

bool apply_input(void* raw) {
    const auto& w = *static_cast<const InputWrite*>(raw);
    const auto& f = w.frame;
    if (!available() || world_stopping(f.authority.body.world_epoch)) return false;
    GroundCommand ground{};
    if (!prepare_ground(f.move.x, f.move.z, f.look.x, f.look.z, KILN_GROUND_RUN, &ground) ||
        !write_ground(w.data, w.size, input_layout, ground)) return false;
    std::memcpy(w.data + input_layout.input.world_move + sizeof(float), &f.move.y, sizeof(float));
    std::memcpy(w.data + input_layout.input.local_move + sizeof(float), &f.move.y, sizeof(float));
    const double look_length = std::hypot(static_cast<double>(f.look.x), f.look.y, f.look.z);
    if (look_length > 0) {
        const float facing[] = {static_cast<float>(f.look.x / look_length), static_cast<float>(f.look.y / look_length),
                                static_cast<float>(f.look.z / look_length)};
        std::memcpy(w.data + input_layout.look, facing, sizeof facing);
    }
    if (f.move.y != 0) w.data[input_layout.input.speed] = 3;
    return true;
}

struct EventWrite {
    KilnProgramCtx* context;
    const Frame& frame;
};

bool enqueue_flight_event(void* raw) {
    const auto& write = *static_cast<const EventWrite*>(raw);
    const auto& f = write.frame;
    if (!available() || world_stopping(f.authority.body.world_epoch)) return false;
    const FlyingEvent event{0, f.authority.body.entity, 0};
    const KilnStr name = !f.start ? kStop : f.enter ? kEnter : kStart;
    return world->program_emit(write.context, name, &event, sizeof event) == KILN_OK;
}

void KILN_CALL each(KilnProgramCtx* ctx, uint64_t* iter, KilnEntity, void*) {
    if (!frame_ready.load(std::memory_order_acquire) || !available()) return;
    const bool allow_ridden = player_flight_allowed();
    for (auto& f : frames) {
        if (!allowed(f.owner, f.authority)) continue;
        const KilnEntity entity = f.authority.body.entity;
        if (!f.quiet) {
            uint32_t size = 0;
            auto* input = static_cast<uint8_t*>(world->write_other(ctx, iter[input_slot], entity, &size));
            InputWrite write{input, size, f};
            const bool moving = f.move.x != 0 || f.move.y != 0 || f.move.z != 0;
            if (!g_broker->with_flight_authority(f.owner, f.authority.lease, f.authority.body,
                                                 f.authority.transition_sequence, allow_ridden, &apply_input, &write,
                                                 moving)) continue;
            f.input_written = true;
        }
        if (!f.start && !f.stop) continue;
        // program_emit copies the event for a later engine program while the broker holds current authority.
        EventWrite event{ctx, f};
        const bool enqueued = g_broker->with_flight_authority(f.owner, f.authority.lease, f.authority.body,
            f.authority.transition_sequence, allow_ridden, &enqueue_flight_event, &event);
        f.start_enqueued = f.start && enqueued;
        if (f.stop && enqueued) std::atomic_ref(f.stop_enqueued).store(true, std::memory_order_release);
    }
}

void report_ridden(uint32_t reason, const std::string& why) {
    if (reason == ridden_reported && why == ridden_said) return;
    ridden_reported = reason;
    ridden_said = why;
    ridden_report(reason, why);
}

// The row of players' flight: the flight itself, both riding switches, and a seat that can carry a player.
void ridden_status(uint32_t flight_reason, const std::string& flight_why) {
    if (flight_reason != KILN_CAP_REASON_NONE)
        return report_ridden(flight_reason, "creature_control.flight: " + flight_why);
    if (ridden_held) return report_ridden(KILN_CAP_REASON_POLICY, "players' flight is held by capability policy");
    if (!riding_answers())
        return report_ridden(KILN_CAP_REASON_SERVICE_MISSING,
                             "players can't fly on creatures: kiln.world doesn't answer its riding switches");
    const uint32_t on = airborne->riding();
    if (!(on & KILN_WORLD_RIDING_FLIGHT))
        return report_ridden(KILN_CAP_REASON_POLICY,
                             R"(player flight is off on this server (kiln.json "riding": {"playerFlight": false}))");
    if (!(on & KILN_WORLD_RIDING_CARRY))
        return report_ridden(KILN_CAP_REASON_POLICY,
                             R"(player carry is off on this server (kiln.json "riding": {"playerCarry": false}))");
    KilnCapRow row{};
    row.size = sizeof row;
    if (caps->find(str("attachments.player"), &row) != KILN_OK || row.state != KILN_CAP_AVAILABLE)
        return report_ridden(row.reason ? row.reason : uint32_t{KILN_CAP_REASON_POLICY},
                             "attachments.player: " + std::string(row.text.ptr ? row.text.ptr : "", row.text.len));
    report_ridden(KILN_CAP_REASON_NONE, kRiddenAvailable);
}

// The row of a flight's own body: the flight itself and the places in the game's sweep.
void body_status(uint32_t reason, std::string why) {
    if (reason == KILN_CAP_REASON_NONE) reason = flight_body_state(&why);
    if (reason == body_reported) return;
    body_reported = reason;
    flight_body_report(reason, reason == KILN_CAP_REASON_NONE ? std::string(kBodyAvailable) : why);
}

void status(uint32_t reason, const std::string& why) {
    // Queries publishes its exclusion row independently during on_ready.
    // Evaluate it at the server barrier, after all services have initialized.
    const bool can_land = landing_available && reason == KILN_CAP_REASON_NONE &&
                          capability_available("queries.placement_exclusions");
    const bool changed = reported != reason;
    ridden_status(reason, why);
    body_status(reason, why);
    if (!changed && can_land == landing_ready) return;
    reported = reason;
    landing_ready = can_land;
    if (changed) {
        flight_report(reason, why);
        if (profiles_available) flight_profiles_report(reason, why);
    }
    if (landing_available) {
        if (reason == KILN_CAP_REASON_NONE && !can_land)
            landing_report(KILN_CAP_REASON_POLICY, "landing needs incarnation-checked placement exclusions");
        else landing_report(reason, reason == KILN_CAP_REASON_NONE ? std::string(kLandingAvailable) : why);
    }
}

void fill(const Flight& f, KilnFlightState* out) {
    // Falling is only the reading's word: this state says LostAuthority there, as it always has.
    const auto phase = f.phase == FlightPhase::Falling ? FlightPhase::LostAuthority : f.phase;
    out->phase = static_cast<uint32_t>(phase);
    out->result = KILN_FLIGHT_ACCEPTED;
    if (phase == FlightPhase::LostAuthority) out->result = KILN_FLIGHT_NO_AUTHORITY;
    if (phase == FlightPhase::TimedOut || (phase == FlightPhase::Airborne && !f.stores.ready(step)))
        out->result = KILN_FLIGHT_NOT_READY;
    // A landing broken off by a knock-down is no answer on the ground any more.
    if (f.landing.aborted && phase != FlightPhase::LostAuthority && phase != FlightPhase::Grounded)
        out->result = KILN_FLIGHT_LANDING_ABORTED;
    out->command_step = f.command_step;
    out->velocity_x = f.velocity.x;
    out->velocity_y = f.velocity.y;
    out->velocity_z = f.velocity.z;
    out->clearance_metres = f.clearance;
}

// The flight of this lease, or nullptr: none, another lease's, or only a watch. With flights_mu held.
Flight* flight_of(KilnOwner owner, const KilnFlightAuthority& a) {
    const auto i = flights.find(a.body.entity);
    return i != flights.end() && !i->second.passive && i->second.owner == owner && match(i->second.authority, a)
               ? &i->second : nullptr;
}

// The flight of this lease, or a watch on a body the engine flies without one (made here). Null: it doesn't fly.
// With flights_mu held.
Flight* flight_or_watch(KilnOwner owner, const KilnFlightAuthority& a, bool flying) {
    const auto i = flights.find(a.body.entity);
    if (i != flights.end() && i->second.owner == owner && match(i->second.authority, a)) return &i->second;
    if (!flying) return nullptr;
    Flight watch{owner, a, {}, now_ns};
    watch.passive = watch.reached_air = watch.answers = watch.read = true;
    watch.phase = FlightPhase::Airborne;
    return &flights.insert_or_assign(a.body.entity, watch).first->second;
}

// kiln.world hears of each change between ground and air of a body the controller flies or watches. One that is in the
// air when its flight goes stays as last told until it is seen on the ground; one that is gone isn't told again.
void note_in_air() {
    if (!airborne || !airborne->set || !ledger) return;
    std::vector<KilnEntity> bodies;
    {
        std::lock_guard lock(flights_mu);
        bodies.reserve(flights.size());
        for (const auto& [entity, f] : flights) bodies.push_back(entity);
    }
    for (const auto entity : bodies) {
        uint64_t flags = 0;
        uint32_t incarnation = 0;
        if (!actor_flags(entity, &flags) || !(flags & kFlying) || ledger->current(entity, &incarnation) != KILN_OK ||
            !incarnation) continue;
        const auto [it, added] = noted_in_air.try_emplace(entity, incarnation);
        if (!added && it->second == incarnation) continue;
        it->second = incarnation;
        airborne->set(entity, incarnation, 1);
    }
    for (auto it = noted_in_air.begin(); it != noted_in_air.end();) {
        uint32_t incarnation = 0;
        const auto rc = ledger->current(it->first, &incarnation);
        if (rc == KILN_ERR_NOT_FOUND || (rc == KILN_OK && incarnation != it->second)) {
            it = noted_in_air.erase(it);
        } else if (rc == KILN_OK && standing(it->first)) {
            airborne->set(it->first, incarnation, 0);
            it = noted_in_air.erase(it);
        } else {
            ++it;
        }
    }
}

const char* phase_name(FlightPhase phase) {
    switch (phase) {
        case FlightPhase::Grounded: return "Grounded";
        case FlightPhase::TakingOff: return "TakingOff";
        case FlightPhase::Airborne: return "Airborne";
        case FlightPhase::Landing: return "Landing";
        case FlightPhase::TimedOut: return "TimedOut";
        case FlightPhase::LostAuthority: return "LostAuthority";
        case FlightPhase::Falling: return "Falling";
    }
    return "?";
}

// A line for the log with what Kiln sees of the body. Only on a change, never per step.
void say(const Flight& f, uint64_t flags, bool landing, const char* what) {
    const KilnEntity entity = f.authority.body.entity;
    FlightVector v{};
    KilnVec3 p{};
    velocity_of(entity, v);
    position_of(entity, p);
    char height[40] = "the ground below not known", line[384];
    if (f.ground == KILN_FLIGHT_GROUND_FOUND) std::snprintf(height, sizeof height, "%.1f m above the ground", f.height);
    else if (f.ground == KILN_FLIGHT_GROUND_NONE) std::snprintf(height, sizeof height, "no ground below");
    std::snprintf(line, sizeof line, "flight of creature #%llu: %s (actor state 0x%llx, %.1f m/s, %s, %s, at %.1f %.1f %.1f)",
                  static_cast<unsigned long long>(entity), what, static_cast<unsigned long long>(flags),
                  std::hypot(static_cast<double>(v.x), v.y, v.z), height, landing ? "landing" : "not landing", p.x, p.y, p.z);
    said.emplace_back(line);
}

// Watches a flight through one step: when it ends or falls by itself, the log says why.
struct EndLine {
    const Flight& f;
    const uint64_t& flags;
    const char* why = nullptr;
    const FlightPhase was = f.phase;
    const bool landing = f.landing.active;

    ~EndLine() {
        if (f.phase == was || (f.phase != FlightPhase::LostAuthority && f.phase != FlightPhase::TimedOut &&
                               f.phase != FlightPhase::Falling)) return;
        const char* reason = why ? why : landing ? "the landing did not end on the ground"
                             : f.phase == FlightPhase::TimedOut ? "it did not leave the ground within 10 s"
                                                                : "it neither flies nor stands";
        char what[160];
        std::snprintf(what, sizeof what, "%s -> %s: %s", phase_name(was), phase_name(f.phase), reason);
        say(f, flags, landing, what);
    }
};

// Whether the flight goes on with this body. One that is alive but not ready is waited for, with a line when that begins
// and ends.
bool goes_on(Flight& f, Body body, uint64_t flags, uint64_t sim_ns, EndLine& end) {
    const bool waits = body == Body::NotReady && f.reached_air;
    const uint64_t waited = waits == f.waits && waits && sim_ns > f.waits_since ? sim_ns - f.waits_since : 0;
    if (waits && !f.waits) {
        f.waits_since = sim_ns;
        say(f, flags, f.landing.active,
            "waits, the body is not ready for gameplay (is the terrain there loaded, is a player near?)");
    } else if (f.waits && body == Body::Ready) {
        char what[64];
        std::snprintf(what, sizeof what, "goes on, the body is ready again after %.1f s",
                      static_cast<double>(sim_ns - std::min(sim_ns, f.waits_since)) / kSecond);
        say(f, flags, f.landing.active, what);
    }
    f.waits = waits;
    if (body == Body::Ready || (waits && waited < kReadyPatience)) return true;
    end.why = body == Body::Gone   ? "the body is gone"
              : body == Body::Dead ? "the body is dead"
              : waits              ? "the body was not ready for gameplay for 30 s"
              : f.reached_air      ? "the body is not ready for gameplay"
                                   : "it did not leave the ground within 10 s, the body was not ready for gameplay";
    return false;
}

// Nothing of a landing runs out while its body waits. At a run the way of the last step says nothing afterwards.
void hold_landing(Landing& land, uint64_t passed) {
    land.started += passed;
    land.last_safe += passed;
    if (land.stop_sent) land.stop_sent_ns += passed;
    land.was_dt = 0;
}

struct Request {
    uint32_t mode = KILN_FLIGHT_HOVER;
    bool defaults = true;            // the body's and the declared limits
    bool declared_coasting = false;  // momentum: own limits, but the declared coasting
    FlightTuning tuning{};
    MomentumTuning momentum{};
    bool take_off = false;  // the 0.2.0-dev.33.28 call: with a style, and it takes a flying body over at its speed
    uint32_t style = KILN_TAKE_OFF_LIFT;
    bool shaped = false;
    KilnFlightBody body{};
};

// What a flight needs of a body, whatever the request: KILN_FLIGHT_ACCEPTED, or why not.
uint32_t body_answer(KilnEntity entity, const void** config, uint64_t* flags, bool* action) {
    uint32_t n = 0;
    *config = world->template_component(entity, flying_hash, &n);
    FlightVector actual{};
    if (!*config || n != 176 || !world->component(entity, dynamic_hash, nullptr) || !has_flight_input(entity) ||
        !velocity_of(entity, actual)) return KILN_FLIGHT_UNSUPPORTED_BODY;
    if (!read_actor(entity, flags, action)) return KILN_FLIGHT_NOT_READY;
    // A collider awaiting its first sample can become ready. A body without that component cannot take off and must
    // not acquire the input channel.
    if (!(*flags & kFlying) && !world->component(entity, collider_hash, nullptr)) return KILN_FLIGHT_UNSUPPORTED_BODY;
    return KILN_FLIGHT_ACCEPTED;
}

KilnResult begin_flight(KilnOwner owner, const KilnFlightAuthority* a, const Request& q, KilnFlightState* out) {
    *out = KilnFlightState{sizeof *out, KILN_FLIGHT_GROUNDED, KILN_FLIGHT_UNAVAILABLE, 0, 0, 0, 0, 0, -1};
    if (!available() || (q.defaults && !profiles_available))
        return KILN_OK;
    out->result = KILN_FLIGHT_NO_AUTHORITY;
    if (!allowed(owner, *a)) {
        if (q.take_off && waits(owner, *a)) out->result = KILN_FLIGHT_NOT_READY;
        return KILN_OK;
    }
    {
        std::lock_guard lock(flights_mu);
        if (Flight* f = flight_of(owner, *a)) {
            // From the ground the next take-off chooses its mode and limits anew, and takes over a body the engine has
            // flown since; on the way up or in the air the flight in force stays.
            uint64_t state = 0;
            const bool known = actor_flags(a->body.entity, &state);
            const bool anew = f->phase == FlightPhase::Grounded ||
                              (f->phase == FlightPhase::TimedOut && known &&
                               ((state & kFlying) ? q.take_off
                                                  : (state & kGrounded) || (q.take_off && in_water(a->body.entity))));
            if (!anew) {
                if (q.take_off && f->phase == FlightPhase::Landing) {
                    // "Fly on", whatever mode it names: the flight stays in its own.
                    const bool off = !engine_lands(*f);
                    if (off) call_off_landing(*f);
                    fill(*f, out);
                    out->result = off ? KILN_FLIGHT_ACCEPTED : KILN_FLIGHT_NOT_READY;
                    return KILN_OK;
                }
                fill(*f, out);
                if (f->mode != q.mode || (q.take_off && f->phase == FlightPhase::Falling))
                    out->result = KILN_FLIGHT_NOT_READY;
                return KILN_OK;
            }
        }
    }
    const void* config = nullptr;
    uint64_t flags = 0;
    bool action = false;
    out->result = body_answer(a->body.entity, &config, &flags, &action);
    if (out->result != KILN_FLIGHT_ACCEPTED) return KILN_OK;
    const bool running = q.style == KILN_TAKE_OFF_RUNNING && !(flags & kFlying);
    if (running && !entry_available) {
        out->result = KILN_FLIGHT_UNAVAILABLE;
        return KILN_OK;
    }
    // The engine's take-off asks for neither ground nor water, and once it flies the water has no hold on the body: the
    // game picks the movement state "flying" before "swimming". start_flight keeps its rule.
    const bool afloat = q.take_off && in_water(a->body.entity);
    if (!running && !(flags & (kFlying | kGrounded)) && !afloat) {
        out->result = KILN_FLIGHT_NOT_READY;
        return KILN_OK;
    }
    FlightTuning tuning = q.tuning;
    MomentumTuning momentum = q.momentum;
    const bool momentum_mode = q.mode == KILN_FLIGHT_MOMENTUM;
    if (q.defaults || q.declared_coasting) {
        DeclaredFlightProfile profile{};
        std::string profile_warn;
        out->result = KILN_FLIGHT_UNAVAILABLE;
        if (!profiles_available || !declared_profile(momentum_mode, true, &profile, &profile_warn)) return KILN_OK;
        if (!profile_warn.empty())
            warn_soft_once(owner, kWarnProfile,
                           "kiln:movementProfiles (%s): %s; applying as asked",
                           momentum_mode ? "kiln:momentum" : "kiln:hover", profile_warn.c_str());
        out->result = KILN_FLIGHT_UNSUPPORTED_BODY;
        if (q.defaults && !body_defaults(owner, a->body.entity, config, profile.acceleration_multiplier, &tuning)) return KILN_OK;
        momentum = profile.momentum;
    }
    Flight f{owner, *a, tuning, now_ns};
    f.mode = q.mode;
    f.momentum = momentum;
    f.running = running;
    f.answers = q.take_off;
    f.shaped = q.shaped;
    f.body = q.body;
    f.coasting = running;  // the speed of the run is kept, the mode takes over from it
    if ((flags & kFlying) && !action) {
        f.reached_air = true;
        f.phase = FlightPhase::Airborne;
        f.coasting = q.take_off;
    }
    {
        std::lock_guard lock(flights_mu);
        if (const auto old = flights.find(a->body.entity); old != flights.end() && match(old->second.authority, *a))
            // the same lease went on asking
            f.answers |= old->second.answers, f.read |= old->second.read;
        flights.insert_or_assign(a->body.entity, f);
    }
    fill(f, out);
    out->result = KILN_FLIGHT_ACCEPTED;
    return KILN_OK;
}

// The body's velocity as measured, without what only turned it about a point of it in the step that ran last.
bool flown_velocity(const Flight& f, FlightVector& v) {
    if (!velocity_of(f.authority.body.entity, v)) return false;
    FlightTurn last = f.ran;
    for (const auto& frame : frames)  // the step this frame is for has run already
        if (frame.authority.body.entity == f.authority.body.entity && std::atomic_ref(frame.stores_observed).load(std::memory_order_relaxed))
            last = {frame.velocity, frame.turn};
    v = without_turn(v, last);
    return true;
}

// After the step's orders: which creatures the movement step looks out for, with what body and in which rotation.
void follow_in_the_air() {
    {
        std::lock_guard lock(flights_mu);
        for (const auto& [entity, f] : flights) {
            uint64_t flags = 0;
            // The body is there before the first step in the air: the step itself sees whether the creature flies.
            const bool shaped = f.shaped && !f.passive && !over(f) && f.phase != FlightPhase::LostAuthority;
            const bool read = f.read && actor_flags(entity, &flags) && (flags & kFlying);
            if (!shaped && !read) continue;
            InTheAir creature;
            creature.entity = entity;
            creature.body = shaped ? &f.body : nullptr;
            creature.read = read;
            if (shaped) attitude_next(entity, creature.rotation);
            velocity_of(entity, creature.velocity);
            contact_follow(creature);
        }
    }
    contact_commit(server_storage.load(std::memory_order_acquire));
}

}  // namespace

bool flight_register(const KilnWorldApi* w, bool landing_layout, bool profile_layout, bool entry_layout,
                     bool run_layout, bool attitude_layout, bool body_layout, bool contact_layout,
                     bool water_layout, std::string* why) {
    static_assert(sizeof(FlyingEvent) == 16 && offsetof(FlyingEvent, target) == 8); // kiln-game-value: kiln.types keen::ecs::StartFlyingEvent/StopFlyingEvent/EnterFlyingStateEvent size and targetId offset (types_guard.h rows checked before registration)
    if (registered) {
        *why = "flight already registered";
        return false;
    }
    landing_available = false;
    profiles_available = false;
    reported = KILN_CAP_REASON_SESSION;
    collider_config_hash = 0;
    collider_hash = 0;
    transform_hash = 0;
    slope_hash = 0;
    world = w;
    constexpr uint32_t required = KILN_WORLD_CAP_WRITE_OTHER | KILN_WORLD_CAP_MULTI_EVENTS;
    if (!g_api || !g_api->service || !g_api->world || !g_api->feature || !g_api->constant ||
        !has_template_component_api(world) ||
        !world->capabilities || (world->capabilities() & required) != required || !world->component_hash ||
        !world->register_program || !world->unregister_program || !world->program_info || !world->program_slot ||
        !world->program_emit || !world->write_other || !world->component || !world->position) {
        *why = "flight needs checked world input, position and native events";
        return false;
    }
    if (!kiln::gate::functions::bound()) kiln::gate::functions::bind_from(g_api);
    queries = static_cast<const KilnQueriesApi*>(g_api->service(str(KILN_QUERIES_SERVICE), KILN_QUERIES_VERSION));
    if (!queries || queries->header.size < offsetof(KilnQueriesApi, ray_voxels_by) + sizeof(queries->ray_voxels_by) ||
        !queries->ray_voxels_by || !g_api->feature(str("queries.voxel_ray"))) {
        *why = "flight needs the terrain voxel column query";
        return false;
    }
    const auto* functions = kiln::gate::functions::bound();
    if (!functions || functions->header.size < offsetof(KilnGateFunctionsApi, call) + sizeof(functions->call) ||
        !functions->call || !functions->subscribe_tap || !functions->unsubscribe) {
        *why = "flight needs entity calls and reversible velocity subscriptions";
        return false;
    }
    const auto active = ActiveTap::address();
    const auto neutral = NeutralTap::address();
    if (!g_api->feature(str("creature_flight.velocity_stores")) ||
        !kiln::gate::functions::world::currentEntityId::is_resolved() ||
        !active || !neutral || !ActiveTap::is_resolved() || !NeutralTap::is_resolved() ||
        active == neutral || g_api->constant(str("world.storage"), &storage_offset) != KILN_OK || storage_offset < 0) {
        *why = "flight needs both checked stores and the server world identity in the job context";
        return false;
    }
    input_hash = world->component_hash(kInput);
    actor_hash = world->component_hash(str("Actor"));
    velocity_hash = world->component_hash(str("Velocity"));
    flying_hash = world->component_hash(str("Flying"));
    dynamic_hash = world->component_hash(str("DynamicFlying"));
    locomotion_hash = water_layout ? world->component_hash(str("DynamicLocomotion")) : 0;
    collider_hash = world->component_hash(str("MovementCollider"));
    if (!input_hash || !actor_hash || !velocity_hash || !flying_hash || !dynamic_hash || !collider_hash) {
        *why = "flight needs actor, actor input, velocity, flying and movement collider components";
        return false;
    }
    caps = static_cast<const KilnCapsApi*>(g_api->service(str(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, find) + sizeof(caps->find) || !caps->find ||
        kiln_caps_held(caps, str("creature_control.flight"))) {
        *why = "flight needs capability policy and query status";
        return false;
    }
    movement_hash = world->component_hash(str("Movement"));
    airborne = static_cast<const KilnWorldAirborneInternalApi*>(
        g_api->service(str(KILN_WORLD_AIRBORNE_INTERNAL_SERVICE), KILN_WORLD_AIRBORNE_INTERNAL_VERSION));
    if (airborne && (airborne->header.version != KILN_WORLD_AIRBORNE_INTERNAL_VERSION ||
                     airborne->header.size < offsetof(KilnWorldAirborneInternalApi, set) + sizeof(airborne->set)))
        airborne = nullptr;
    ledger = static_cast<const KilnWorldLifetimeInternalApi*>(
        g_api->service(str(KILN_WORLD_LIFETIME_INTERNAL_SERVICE), KILN_WORLD_LIFETIME_INTERNAL_VERSION));
    if (ledger && (ledger->header.version != KILN_WORLD_LIFETIME_INTERNAL_VERSION ||
                   ledger->header.size < offsetof(KilnWorldLifetimeInternalApi, current) + sizeof(ledger->current) ||
                   !ledger->current))
        ledger = nullptr;
    ridden_held = kiln_caps_held(caps, str(kRiddenRow));
    report_ridden(KILN_CAP_REASON_SESSION, "awaiting the ordered flight program in the server world");
    profiles = static_cast<const KilnRegistryDeclaredApi*>(g_api->service(str(KILN_REGISTRY_DECLARED_SERVICE),
                                                                          KILN_REGISTRY_DECLARED_VERSION));
    DeclaredFlightProfile hover_profile{}, momentum_profile{};
    profiles_available = profile_layout && movement_hash && profiles &&
        profiles->header.size >= offsetof(KilnRegistryDeclaredApi, resolved_json) + sizeof(profiles->resolved_json) &&
        profiles->resolved_json && declared_profile(false, false, &hover_profile) &&
        declared_profile(true, false, &momentum_profile) &&
        !kiln_caps_held(caps, str("creature_control.flight.profiles"));
    if (profiles_available) flight_profiles_report(KILN_CAP_REASON_SESSION, "awaiting the ordered flight program in the server world");
    else flight_profiles_report(KILN_CAP_REASON_SYMBOL_MISSING, "default flight needs the guarded movement fields and kiln:movementProfiles");
    // The query can return a clear box only with all three proofs. In particular
    // a resident, empty overlap alone cannot certify the absence of a collider.
    const bool placement_qualified = g_api->feature(str("qualified/queries.collider_volume")) &&
        g_api->feature(str("qualified/queries.collider_residency"));
    collider_config_hash = world->component_hash(str("MovementColliderConfig"));
    slope_hash = world->component_hash(str("SlopeConfig"));
    transform_hash = world->component_hash(str("CurrentTransform"));
    landing_available = placement_qualified && landing_layout && collider_hash && collider_config_hash && transform_hash &&
        queries->header.size >= offsetof(KilnQueriesApi, placement_volume_by) + sizeof(queries->placement_volume_by) &&
        queries->placement_volume_by && !kiln_caps_held(caps, str("creature_control.flight.landing"));
    if (landing_available) {
        landing_report(KILN_CAP_REASON_SESSION, "awaiting the ordered flight program in the server world");
    } else if (!placement_qualified) {
        landing_report(KILN_CAP_REASON_POLICY, "controlled landing needs verified collider overlap and residency");
    } else {
        landing_report(KILN_CAP_REASON_SERVICE_MISSING, "controlled landing needs loaded body-volume checks and matching layout");
    }
    input_layout = {{g_layout.input_size, g_layout.input_local_move, g_layout.input_world_move, g_layout.input_speed},
                    g_layout.input_look};
    KilnProgramDesc d{};
    d.size = sizeof d;
    d.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY;
    d.name = str("kiln_flight_drive");
    d.each = &each;
    d.other_write = KilnNames{&kInput, 1, 0};
    KilnStr events[3] = {kStart};
    uint32_t event_count = 1;
    if (landing_available) events[event_count++] = kStop;
    entry_available = entry_layout;
    if (entry_available) events[event_count++] = kEnter;
    run_available = run_layout;
    d.events_out = KilnNames{events, event_count, 0};
    auto active_sub = ActiveTap::modify<&active_velocity_store>(g_owner, 0, 0, "creature-flight/active", &store_disabled);
    if (!active_sub) {
        *why = "flight could not subscribe to the active velocity store";
        return false;
    }
    auto neutral_sub = NeutralTap::modify<&neutral_velocity_store>(g_owner, 0, 0, "creature-flight/neutral", &store_disabled);
    if (!neutral_sub) {
        *why = "flight could not subscribe to the neutral velocity store";
        return false;
    }
    // Keep both subscriptions scoped until the ordered input program is usable.
    bool taken = world->register_program(g_owner, &d, &program) == KILN_OK && program;
    if (!taken && entry_available) {
        // A world that won't send the enter event loses the take-off at a run alone.
        entry_available = false;
        --d.events_out.count;
        program = 0;
        taken = world->register_program(g_owner, &d, &program) == KILN_OK && program;
    }
    if (!taken) {
        *why = "the world refused the flight input program";
        return false;
    }
    input_slot = world->program_slot(program, KILN_SLOT_OTHER_WRITE, kInput);
    if (input_slot < 0 || stores_faulted.load(std::memory_order_acquire)) {
        world->unregister_program(program);
        program = 0;
        *why = "flight lost a velocity store or the ActorInput write slot";
        return false;
    }
    attitude_init(world, attitude_layout);
    contact_init(world, body_layout, contact_layout, kiln_caps_held(caps, str(kBodyRow)));
    flight_body_report(KILN_CAP_REASON_SESSION, "awaiting the ordered flight program in the server world");
    // After both succeed the core retires them with the service owner. No DLL teardown callback.
    active_tap = active_sub.detach();
    neutral_tap = neutral_sub.detach();
    registered = true;
    return true;
}

void flight_pre(uint64_t next_epoch, uint32_t broker_id, const KilnTickInfo* tick, uint64_t sim_ns) {
    if (!registered) return;
    attitude_pre(next_epoch, tick, ledger);  // first: a body left tilted comes back whatever flight does below
    attitude_commit();  // before the orders: they ask whether the body will really turn
    contact_pre(next_epoch, tick ? tick->step : 0);
    frame_ready.store(false, std::memory_order_release);
    watch_attachments();
    if (!kiln::gate::functions::world::currentEntityId::is_resolved() ||
        !ActiveTap::is_resolved() || !NeutralTap::is_resolved()) store_disabled(0);
    const bool faulted = stores_faulted.load(std::memory_order_acquire);
    const bool permitted = flight_runtime_allowed();
    const bool ray = capability_available("queries.voxel_ray");
    if (faulted || !permitted || !ray) {
        {
            std::lock_guard lock(flights_mu);
            flights.clear();
        }
        frames.clear();
        if (next_epoch != epoch) noted_in_air.clear(), attached.clear(), box_step = 0;
        epoch = next_epoch;
        step = tick ? tick->step : 0;
        now_ns = sim_ns;
        server_storage.store(0, std::memory_order_release);
        note_in_air();  // a body left in the air is still watched until it stands
        if (faulted) status(KILN_CAP_REASON_FAULTED, "flight lost an entity or velocity binding");
        else if (!permitted) status(KILN_CAP_REASON_POLICY, "EntityLifetimeUnverified: flight requires a ready lifetime ledger "
                                                            "and any required lab session");
        else status(KILN_CAP_REASON_SERVICE_MISSING, "flight lost the terrain voxel column query");
        return;
    }
    {
        std::lock_guard lock(flights_mu);
        if (next_epoch != epoch) {
            flights.clear();
            soft_warned.clear();
            noted_in_air.clear();
            attached.clear();
            box_step = 0;
        }
        for (auto& [entity, f] : flights) f.ran = {};
        for (const auto& frame : frames) {
            auto i = flights.find(frame.authority.body.entity);
            if (i == flights.end() || !match(i->second.authority, frame.authority)) continue;
            const auto observed = std::atomic_ref(frame.stores_observed).load(std::memory_order_relaxed);
            // An order of the caller's steers the body through the active store alone: that store is witness enough.
            i->second.stores.record(step, !frame.input_written ? 0
                                          : frame.ordered && observed ? observed | NeutralStore : observed);
            if (observed) i->second.ran = {frame.velocity, frame.turn};
            if (frame.start_enqueued) {
                i->second.start_sent = true;
                i->second.last_start_ns = sim_ns;
            }
            if (frame.stop_enqueued) {
                i->second.landing.stop_sent = true;
                i->second.landing.stop_sent_ns = sim_ns;
            }
        }
    }
    frames.clear();
    epoch = next_epoch;
    step = tick ? tick->step : 0;
    const uint64_t passed = sim_ns > now_ns ? sim_ns - now_ns : 0;
    now_ns = sim_ns;
    KilnProgramInfo info{};
    info.size = sizeof info;
    const bool run = epoch && step && broker_id && !world_stopping(epoch) && world->program_info(program, &info) == KILN_OK &&
                     info.state == KILN_PROGRAM_ACTIVE && info.engine_id > broker_id;
    const uintptr_t current = run ? g_api->world(KILN_WORLD_SERVER) : 0;
    server_storage.store(current ? current + storage_offset : 0, std::memory_order_release);
    if (!current) {
        {
            std::lock_guard lock(flights_mu);
            flights.clear();  // a recovered program must not resume stale input or a landing
        }
        status(epoch && info.state != KILN_PROGRAM_PENDING ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_SESSION,
               "awaiting an ordered flight program in the server world");
        return;
    }
    if (reported != KILN_CAP_REASON_NONE)
        logf(KILN_LOG_INFO, "flight input program #%u follows creature control broker #%u", info.engine_id, broker_id);
    status(KILN_CAP_REASON_NONE, "");
    const float dt = static_cast<float>(std::min<uint32_t>(tick->clock_delta, 12)) / 60;
    const double moved_for = std::min(double{dt}, kEdgeStep);  // the engine moves a body no further in one step
    edge = flights.empty() ? Edge{} : world_edge();  // only this thread adds or removes a flight
    {
        std::lock_guard lock(flights_mu);  // the loop calls kiln.queries, kiln.world reads and the broker: none calls back here
        next_box();
        for (auto it = flights.begin(); it != flights.end();) {
            auto& f = it->second;
            uint64_t flags = 0;
            // A watch ends where the body stands again.
            const bool ours = allowed(f.owner, f.authority);
            if (!ours || (f.passive && (!actor_flags(f.authority.body.entity, &flags) || standing(f.authority.body.entity)))) {
                if (!ours && !f.passive && f.reached_air && !over(f) && f.phase != FlightPhase::LostAuthority) {
                    actor_flags(f.authority.body.entity, &flags);
                    say(f, flags, f.landing.active, "over, its lease ended or no longer drives the body");
                }
                it = flights.erase(it);
                continue;
            }
            ++it;
            f.walk = KILN_FLIGHT_WALK_NONE;
            if (f.read) contact_take(f.authority.body.entity, &f.contact);
            if (f.passive) {
                look_down(f);
                continue;
            }
            if (over(f)) {
                // Something else may have made it fly again since: that is no body on the ground.
                if (f.answers && actor_flags(f.authority.body.entity, &flags) && (flags & kFlying)) look_down(f);
                else f.ground = KILN_FLIGHT_GROUND_UNKNOWN, f.height = -1, f.far_step = 0;
                continue;
            }
            if (f.phase == FlightPhase::LostAuthority) continue;
            bool action = false;
            EndLine end{f, flags};
            const Body body = read_body(f.authority.body.entity, &flags, &action);
            if (!goes_on(f, body, flags, sim_ns, end)) {
                f.velocity = {};
                f.clearance = -1;
                if (f.reached_air) f.phase = FlightPhase::LostAuthority;
                else if (sim_ns >= f.start_ns && sim_ns - f.start_ns >= 10 * kSecond) f.phase = FlightPhase::TimedOut;
                continue;
            }
            const bool flying = (flags & kFlying) != 0, grounded = (flags & kGrounded) != 0;
            if (f.velocity_order && f.placed) aim_at_place(f, moved_for);
            const bool went_to_place = std::exchange(f.to_place, false);
            // What ends a landing or a fall. A take-off asks for the ground itself.
            const bool down = grounded || (!flying && in_water(f.authority.body.entity));
            if (f.phase == FlightPhase::Falling) {
                if (flying) {  // knocked down and up again: the engine flies it, the stores are witnessed anew
                    f.phase = FlightPhase::Airborne;
                    f.stores = {};
                } else {
                    if (down && !action) f.phase = FlightPhase::Grounded;
                    continue;
                }
            }
            if (f.running && !f.reached_air && !flying) {
                // The engine flies and runs a velocity store in the step that reads the event, so the order (or the
                // speed the body has) stands in the frame before. The ground drive moves the body until then. The steps
                // count from the first try on: an event that never goes out is no reason to wait for good.
                if (++f.entry_steps > kEntrySteps) {
                    f.phase = FlightPhase::Grounded;
                    continue;
                }
                FlightVector keep{};
                if (!f.velocity_order && !velocity_of(f.authority.body.entity, keep)) continue;
                f.velocity = f.velocity_order ? f.order : keep;
                if (f.velocity_order && f.keep_down) f.velocity.y = 0;
                hold_inside(f.authority.body.entity, f.velocity);
                Frame entry{f.owner, f.authority, {}, {}, f.velocity, !f.start_sent, false, true, true};
                entry.enter = entry.quiet = true;
                frames.push_back(entry);
                continue;
            }
            const bool taking_off = !f.reached_air;
            const bool controlled = flying && f.stores.ready(step);
            const bool has_command = controlled && !f.velocity_order && current_ground_command(f.command_step, step);
            FlightVector actual{};
            const bool complete = world->component(f.authority.body.entity, dynamic_hash, nullptr) &&
                                  has_flight_input(f.authority.body.entity) && flown_velocity(f, actual);
            // Losing flight outside a requested touchdown is not a verified landing, even if the engine also raised its
            // grounded flag.
            if (!complete || (!flying && f.reached_air && !f.landing.active)) {
                f.phase = complete ? FlightPhase::Falling : FlightPhase::LostAuthority;
                end.why = complete ? "it is no longer flying, and nobody asked for a landing"
                                   : "a component a flight needs is gone from the body";
                f.velocity = {};
                f.clearance = -1;
                continue;
            }
            // The speed of a step to a place is a way over a step's length, and no speed the body shall go on with: one metre
            // is 60 m/s. What it had before is left, unless it came to the place more slowly.
            const FlightVector measured = actual;
            if (went_to_place && std::hypot(actual.x, actual.y, actual.z) > std::hypot(f.before.x, f.before.y, f.before.z))
                actual = f.before;
            if (flying) look_down(f);
            f.clearance = flying && f.ground == KILN_FLIGHT_GROUND_FOUND ? f.height : -1;
            // The two modes need the ground below for their ceiling alone: with an open one they fly without it too.
            const float height = f.clearance < 0 && std::isinf(f.tuning.ceiling_metres) ? 0 : f.clearance;
            FlightVector move{};
            bool stop = false;
            if (f.landing.active && f.waits) {
                hold_landing(f.landing, passed);
            } else if (f.landing.active) {
                const auto update = update_landing(f, sim_ns, flying, down, action, dt, actual);
                if (controlled || f.landing.running || f.landing.drop) { move = update.move; stop = update.stop; }
                if (f.landing.drop && f.phase == FlightPhase::Falling)
                    end.why = "its mod ended the flight here, and nothing holds the body";
            } else {
                // A take-off at a run waits for no action: flying is flying.
                f.phase = flight_phase(flying, grounded, action && !f.running, taking_off,
                                       static_cast<float>(sim_ns - f.start_ns) / kSecond);
                if (has_command) move = f.move;
            }
            if (f.phase == FlightPhase::TimedOut || f.phase == FlightPhase::LostAuthority || f.phase == FlightPhase::Grounded ||
                f.phase == FlightPhase::Falling) {
                f.velocity = {};
                f.clearance = -1;
                continue;
            }
            // A landing at a run goes on under its orders until the engine takes the flying flag away.
            const bool touching_down = f.phase == FlightPhase::Landing && f.landing.running;
            const bool steer = flying && (f.phase == FlightPhase::Airborne || touching_down ||
                                          (f.phase == FlightPhase::Landing && !f.landing.stop_sent));
            const bool start_due = !f.start_sent || (sim_ns >= f.last_start_ns && sim_ns - f.last_start_ns >= kTakeoffRetryNs);
            // A lift waits for the ground's first sample; a body that swims has none below it to wait for.
            const bool start = taking_off && !flying && !action && start_due &&
                               (grounded ? collider_ready(f.authority.body.entity)
                                         : in_water(f.authority.body.entity));
            // A velocity order holds for one step; one given while the engine's take-off ran holds for the first step in
            // the air. It asks nothing of the ground below.
            const bool ordered = steer && (f.phase == FlightPhase::Airborne || touching_down) && f.velocity_order &&
                                 (taking_off || current_ground_command(f.command_step, step));
            // Only in the air does a body get a new tilt, and none from the stop event of a landing on.
            uint32_t incarnation = 0;
            FlightVector turn{};
            if (ordered && f.tilted && !stop && !f.landing.stop_sent && ledger &&
                ledger->current(f.authority.body.entity, &incarnation) == KILN_OK && incarnation) {
                // The engine turns a body about its feet and moves it in the same step: moved the other way as far as the
                // point swings out, the point stays. The collision body turns with the same rotation from the same feet.
                float is[4]{};
                if (f.pivoted && attitude_turns()) attitude_read(f.authority.body.entity, is);
                if (unit_rotation(is)) turn = turn_velocity(is, f.attitude, f.pivot, moved_for);
                attitude_order(f.authority.body.entity, incarnation, f.attitude);
            }
            // Without an order a landing at a run keeps the way over ground and sinks.
            const bool as_is = ordered || (steer && touching_down);
            f.reached_air |= steer;
            f.velocity = {};
            if (as_is) {
                f.velocity = ordered ? f.order : FlightVector{actual.x, -(kRunSink + f.landing.fall), actual.z};
                if (ordered && f.keep_down)
                    f.velocity = touching_down ? FlightVector{f.order.x, -(kRunSink + f.landing.fall), f.order.z}
                                               : walk_velocity(f, moved_for);
                f.coasting = true;
                const double length = std::hypot(static_cast<double>(f.velocity.x), f.velocity.y, f.velocity.z);
                f.to_place = ordered && f.placed;
                f.before = measured;
                f.held = f.to_place && (length * moved_for < kHeldWay || (f.held && length < kHeldSpeed));
                if (length > 0 && !f.held)
                    move = {static_cast<float>(f.velocity.x / length), static_cast<float>(f.velocity.y / length),
                            static_cast<float>(f.velocity.z / length)};
            } else if (steer) {
                if (f.coasting && std::hypot(actual.x, actual.z) <= f.tuning.horizontal_mps + 0.05f &&
                    std::abs(actual.y) <= f.tuning.climb_mps + 0.05f) f.coasting = false;
                if (f.mode == KILN_FLIGHT_MOMENTUM && f.phase == FlightPhase::Airborne) {
                    // The neutral-store witness also uses the incoming measured velocity for a momentum handoff.
                    f.velocity = momentum_velocity(actual, move, f.tuning, f.momentum, dt, height, f.coasting);
                } else if (controlled) {
                    f.velocity = hover_velocity(actual, move, f.tuning, dt, height, height >= 0, f.coasting);
                } else if (height >= 0) {
                    f.velocity = actual;  // until the mode takes over, the body keeps what it has: no step writes a stop
                }
            }
            hold_inside(f.authority.body.entity, f.velocity);
            FlightVector given{f.velocity.x + turn.x, f.velocity.y + turn.y, f.velocity.z + turn.z};
            hold_inside(f.authority.body.entity, given);
            if (!steer || (height < 0 && !as_is)) move = {};
            Frame frame{f.owner, f.authority, move, has_command || ordered ? f.look : FlightVector{}, given,
                start, stop, steer, controlled || as_is, as_is};
            frame.turn = {given.x - f.velocity.x, given.y - f.velocity.y, given.z - f.velocity.z};
            frame.seconds = static_cast<float>(moved_for);
            frames.push_back(frame);
        }
        look_once();
    }
    for (const auto& line : said) logf(KILN_LOG_INFO, "%s", line.c_str());
    said.clear();
    attitude_commit();
    follow_in_the_air();
    note_in_air();
    frame_ready.store(!frames.empty(), std::memory_order_release);
}

KilnResult flight_start(KilnOwner owner, const KilnFlightAuthority* a, const KilnFlightProfile* p, KilnFlightState* out) {
    if (!a || !out || out->size < sizeof *out || a->body.reserved) return KILN_ERR_INVALID_ARGUMENT;
    FlightTuning tuning{};
    MomentumTuning momentum{};
    bool defaults = !p;
    bool momentum_mode = false;
    if (p) {
        if (p->size < offsetof(KilnFlightProfile, deceleration_mps2) || p->mode > KILN_FLIGHT_MOMENTUM_DEFAULTS)
            return KILN_ERR_INVALID_ARGUMENT;
        defaults = p->mode == KILN_FLIGHT_MOMENTUM_DEFAULTS;
        momentum_mode = p->mode != KILN_FLIGHT_HOVER;
        if (momentum_mode && p->size < sizeof *p) return KILN_ERR_INVALID_ARGUMENT;
        tuning = {p->horizontal_mps, p->climb_mps, p->acceleration_mps2, p->ceiling_metres};
        if (momentum_mode) {
            momentum = {p->deceleration_mps2, p->turn_degrees_per_second};
        }
        if (defaults ? (tuning.horizontal_mps != 0 || tuning.climb_mps != 0 || tuning.acceleration_mps2 != 0 ||
                        tuning.ceiling_metres != 0 || momentum.deceleration_mps2 != 0 || momentum.turn_degrees_per_second != 0)
                     : (!valid_tuning(tuning) || (momentum_mode && !valid_momentum(momentum))))
            return KILN_ERR_INVALID_ARGUMENT;
    }
    Request q{};
    q.mode = momentum_mode ? KILN_FLIGHT_MOMENTUM : KILN_FLIGHT_HOVER;
    q.defaults = defaults;
    q.tuning = tuning;
    q.momentum = momentum;
    return begin_flight(owner, a, q, out);
}

KilnResult flight_submit(KilnOwner owner, const KilnFlightCommand* q, uint32_t* result) {
    if (!q || !result || q->size < sizeof *q || q->reserved || q->authority.body.reserved) return KILN_ERR_INVALID_ARGUMENT;
    FlightVector move{}, look{};
    if (!flight_input({q->move_x, q->move_y, q->move_z}, &move) || !flight_input({q->look_x, q->look_y, q->look_z}, &look))
        return KILN_ERR_INVALID_ARGUMENT;
    *result = KILN_FLIGHT_UNAVAILABLE;
    if (!available()) return KILN_OK;
    *result = KILN_FLIGHT_NO_AUTHORITY;
    if (!allowed(owner, q->authority)) return KILN_OK;
    *result = KILN_FLIGHT_NOT_STARTED;
    std::lock_guard lock(flights_mu);
    Flight* found = flight_of(owner, q->authority);
    if (!found) return KILN_OK;
    auto& f = *found;
    if (f.phase == FlightPhase::LostAuthority || f.phase == FlightPhase::Falling) {
        *result = KILN_FLIGHT_NO_AUTHORITY;
        return KILN_OK;
    }
    if (f.phase == FlightPhase::TimedOut || f.phase == FlightPhase::Grounded) return KILN_OK;
    if (f.phase != FlightPhase::Airborne || !f.stores.ready(step)) {
        *result = KILN_FLIGHT_NOT_READY;
        return KILN_OK;
    }
    f.landing.aborted = false;
    f.move = move;
    f.look = look;
    f.velocity_order = false;
    f.command_step = step;
    *result = KILN_FLIGHT_ACCEPTED;
    return KILN_OK;
}

KilnResult flight_inspect(KilnOwner owner, const KilnFlightAuthority* a, KilnFlightState* out) {
    if (!a || !out || out->size < sizeof *out || a->body.reserved) return KILN_ERR_INVALID_ARGUMENT;
    *out = KilnFlightState{sizeof *out, KILN_FLIGHT_LOST_AUTHORITY, KILN_FLIGHT_NO_AUTHORITY, 0, 0, 0, 0, 0, -1};
    if (!available()) {
        out->result = KILN_FLIGHT_UNAVAILABLE;
        return KILN_OK;
    }
    if (!allowed(owner, *a)) return KILN_OK;
    std::lock_guard lock(flights_mu);
    const Flight* f = flight_of(owner, *a);
    if (!f) {
        out->result = KILN_FLIGHT_NOT_STARTED;
        return KILN_OK;
    }
    fill(*f, out);
    return KILN_OK;
}

KilnResult flight_land(KilnOwner owner, const KilnFlightAuthority* a, const KilnVec3* site, KilnFlightState* out) {
    if (!site || !std::isfinite(site->x) || !std::isfinite(site->y) || !std::isfinite(site->z))
        return KILN_ERR_INVALID_ARGUMENT;
    const auto rc = flight_inspect(owner, a, out);
    if (rc != KILN_OK || out->result == KILN_FLIGHT_NO_AUTHORITY) return rc;
    if (!landing_ready || !available()) {
        out->result = KILN_FLIGHT_UNAVAILABLE;
        return KILN_OK;
    }
    {
        std::lock_guard lock(flights_mu);
        const Flight* f = flight_of(owner, *a);
        if (!f) return KILN_OK;
        out->result = KILN_FLIGHT_NOT_READY;
        if (f->phase != FlightPhase::Airborne || f->waits || !f->stores.ready(step)) return KILN_OK;
    }
    KilnVec3 p{};
    LandingEnvelope shape{};
    if (!landing_envelope(a->body.entity, &shape) || !position_of(a->body.entity, p)) return KILN_OK;
    if (!in_reach(*site, p)) {
        out->result = KILN_FLIGHT_LANDING_ABORTED;
        return KILN_OK;
    }
    {
        std::lock_guard lock(flights_mu);
        Flight* found = flight_of(owner, *a);
        if (!found) {
            out->result = KILN_FLIGHT_NOT_STARTED;
            return KILN_OK;
        }
        auto& f = *found;
        if (f.phase != FlightPhase::Airborne || f.waits || !f.stores.ready(step)) {
            out->result = KILN_FLIGHT_NOT_READY;
            return KILN_OK;
        }
        f.landing = Landing{*site, now_ns, now_ns, 0, true, false, false};
        f.broken = KILN_LANDING_PENDING;
        f.move = {};
        f.command_step = 0;
        f.phase = FlightPhase::Landing;
        fill(f, out);
    }
    return KILN_OK;
}

namespace {

void unavailable(KilnLandingCheck* out) {
    *out = KilnLandingCheck{sizeof *out, KILN_LANDING_UNAVAILABLE, 0, 0, {}, 0};
}

// A landing at a run goes on under velocity orders until the engine takes the flying flag away.
bool steered_down(const Flight& f, bool flying) { return f.phase == FlightPhase::Landing && f.landing.running && flying; }

}  // namespace

void no_answer(KilnFlightState* out) {
    if (out && out->size >= offsetof(KilnFlightState, result) + sizeof(out->result)) out->result = KILN_FLIGHT_NOT_READY;
}
void no_answer(uint32_t* result) {
    if (result) *result = KILN_FLIGHT_NOT_READY;
}
void no_answer(KilnFlightReading* out) {
    if (out && out->size >= offsetof(KilnFlightReading, take_off) + sizeof(out->take_off))
        out->result = out->take_off = KILN_FLIGHT_NOT_READY;
}
void no_answer(KilnLandingCheck* out) {
    if (out && out->size >= offsetof(KilnLandingCheck, refusal) + sizeof(out->refusal)) out->refusal = KILN_LANDING_PENDING;
}

KilnResult flight_take_off(KilnOwner owner, const KilnFlightAuthority* a, const KilnFlightTakeOff* t,
                           KilnFlightState* out) {
    no_answer(out);
    if (!a || !t || !out || out->size < sizeof *out || a->body.reserved || t->size < offsetof(KilnFlightTakeOff, body) ||
        t->style > KILN_TAKE_OFF_RUNNING || (t->flags & ~uint32_t{KILN_TAKE_OFF_PROFILE | KILN_TAKE_OFF_BODY}) || t->reserved)
        return KILN_ERR_INVALID_ARGUMENT;
    const bool shaped = t->flags & KILN_TAKE_OFF_BODY;
    if (shaped && (t->size < sizeof *t || !valid_flight_body(t->body))) return KILN_ERR_INVALID_ARGUMENT;
    if (shaped) {
        bool far_end = false;
        for (const float n : {t->body.from[0], t->body.from[1], t->body.from[2], t->body.to[0], t->body.to[1], t->body.to[2]})
            far_end |= std::abs(n) > kFarthestPoint;
        if (far_end || t->body.radius < 0.05f || t->body.radius > 8.0f)
            warn_soft_once(owner, kWarnFlightBody,
                           "flight body radius=%.6g / ends outside the tested +-16 m, 0.05..8 m range; thin capsules may tunnel and large ones slow sweeps",
                           t->body.radius);
    }
    const auto& p = t->profile;
    if (p.mode > KILN_FLIGHT_MOMENTUM) return KILN_ERR_INVALID_ARGUMENT;
    Request q{};
    q.mode = p.mode;
    q.take_off = true;
    q.style = t->style;
    q.shaped = shaped;
    if (shaped) q.body = t->body;
    q.defaults = !(t->flags & KILN_TAKE_OFF_PROFILE);
    if (!q.defaults) {
        const bool momentum = p.mode == KILN_FLIGHT_MOMENTUM;
        if (p.size < (momentum ? sizeof p : offsetof(KilnFlightProfile, deceleration_mps2)))
            return KILN_ERR_INVALID_ARGUMENT;
        q.tuning = {p.horizontal_mps, p.climb_mps, p.acceleration_mps2, p.ceiling_metres};
        if (!valid_tuning(q.tuning)) return KILN_ERR_INVALID_ARGUMENT;
        if (momentum) {
            q.momentum = {p.deceleration_mps2, p.turn_degrees_per_second};
            q.declared_coasting = p.deceleration_mps2 == 0 && p.turn_degrees_per_second == 0;
            if (!q.declared_coasting && !valid_momentum(q.momentum)) return KILN_ERR_INVALID_ARGUMENT;
        }
    }
    return begin_flight(owner, a, q, out);
}

KilnResult flight_submit_velocity(KilnOwner owner, const KilnFlightVelocity* q, uint32_t* result) {
    no_answer(result);
    // The first builds of 0.2.0-dev.33.28 ended the struct before `pivot`.
    if (!q || !result || q->size < offsetof(KilnFlightVelocity, pivot) ||
        (q->flags & ~uint32_t{KILN_FLIGHT_VELOCITY_ATTITUDE | KILN_FLIGHT_VELOCITY_PIVOT | KILN_FLIGHT_VELOCITY_PLACE |
                               KILN_FLIGHT_VELOCITY_ON_GROUND}) ||
        q->authority.body.reserved) return KILN_ERR_INVALID_ARGUMENT;
    KilnVec3 place{};
    float place_mps = 0;
    const bool placed = q->flags & KILN_FLIGHT_VELOCITY_PLACE;
    if (placed) {
        if (q->size < sizeof *q || q->velocity_x != 0 || q->velocity_y != 0 || q->velocity_z != 0) return KILN_ERR_INVALID_ARGUMENT;
        place = q->place;
        place_mps = q->max_mps;
        if (!std::isfinite(place.x) || !std::isfinite(place.y) || !std::isfinite(place.z) || !(place_mps >= 0))
            return KILN_ERR_INVALID_ARGUMENT;
    }
    float pivot[3]{};
    const bool pivoted = q->flags & KILN_FLIGHT_VELOCITY_PIVOT;
    if (pivoted) {
        if (q->size < offsetof(KilnFlightVelocity, place) || !(q->flags & KILN_FLIGHT_VELOCITY_ATTITUDE))
            return KILN_ERR_INVALID_ARGUMENT;
        std::memcpy(pivot, q->pivot, sizeof pivot);
        bool far = false;
        for (const float n : pivot) {
            if (!std::isfinite(n)) return KILN_ERR_INVALID_ARGUMENT;
            far |= std::abs(n) > kFarthestPoint;
        }
        if (far)
            warn_soft_once(owner, kWarnFlightPivot,
                           "flight velocity pivot (%.6g, %.6g, %.6g) m is outside the tested +-16 m range; a far pivot can sweep the body rapidly into geometry",
                           pivot[0], pivot[1], pivot[2]);
    }
    for (const float n : {q->velocity_x, q->velocity_y, q->velocity_z, q->look_x, q->look_y, q->look_z})
        if (!std::isfinite(n)) return KILN_ERR_INVALID_ARGUMENT;
    float attitude[4]{};
    const bool tilted = q->flags & KILN_FLIGHT_VELOCITY_ATTITUDE;
    if (tilted) {
        std::memcpy(attitude, q->attitude, sizeof attitude);
        if (!unit_rotation(attitude)) return KILN_ERR_INVALID_ARGUMENT;
        normalize_rotation(attitude);
    }
    *result = KILN_FLIGHT_UNAVAILABLE;
    if (!available()) return KILN_OK;
    if (!allowed(owner, q->authority)) {
        *result = waits(owner, q->authority) ? KILN_FLIGHT_NOT_READY : KILN_FLIGHT_NO_AUTHORITY;
        return KILN_OK;
    }
    *result = KILN_FLIGHT_NOT_STARTED;
    std::lock_guard lock(flights_mu);
    Flight* f = flight_of(owner, q->authority);
    if (!f || f->phase == FlightPhase::TimedOut || f->phase == FlightPhase::Grounded) return KILN_OK;
    if (f->phase == FlightPhase::LostAuthority) {
        *result = KILN_FLIGHT_NO_AUTHORITY;
        return KILN_OK;
    }
    // While the engine takes off the order waits; a fall and a settling landing own the body. A landing at a run goes on
    // under the orders.
    uint64_t flags = 0;
    if (f->phase == FlightPhase::Falling ||
        (f->phase == FlightPhase::Landing &&
         !steered_down(*f, actor_flags(q->authority.body.entity, &flags) && (flags & kFlying)))) {
        *result = KILN_FLIGHT_NOT_READY;
        return KILN_OK;
    }
    f->landing.aborted = false;
    f->order = {q->velocity_x, q->velocity_y, q->velocity_z};
    f->look = {q->look_x, q->look_y, q->look_z};
    f->velocity_order = true;
    f->tilted = tilted;
    std::memcpy(f->attitude, attitude, sizeof f->attitude);
    f->pivoted = pivoted;
    std::memcpy(f->pivot, pivot, sizeof f->pivot);
    f->keep_down = q->flags & KILN_FLIGHT_VELOCITY_ON_GROUND;
    f->placed = placed;
    f->place = place;
    f->place_mps = place_mps;
    if (pivoted) attitude_want();
    f->command_step = step;
    // Keep returning Accepted even while the server holds the body still (isWorldColliderReady == 0 / not ready for
    // gameplay): the newest order is stored for seamless resume, and 0.2.0-dev.33.28-33.30 callers comparing with
    // Accepted keep their flight/ride alive. ReadFlight and FlightPhaseChangedEvent report FlightPhase.Suspended.
    *result = KILN_FLIGHT_ACCEPTED;
    return KILN_OK;
}

namespace {

void tell_contact(const Flight& f, KilnFlightReading* out) {
    if (!f.contact.step) return;
    out->contact = f.contact;
    out->flags |= KILN_FLIGHT_READING_CONTACT;
}

// Where the body will be once the engine has moved it by what this step's frame gives it. Kiln's Pre built the frame and
// the movement runs after the mods. A body the game holds stays, and so does one that no step is left to move. In the step
// that sends the stop event the engine flies the body itself. held: the server stopped moving the body since the Pre
// (KILN_FLIGHT_SUSPENDED). With flights_mu held.
void tell_ahead(const Flight& f, bool held, KilnFlightReading* out) {
    const KilnEntity entity = f.authority.body.entity;
    const auto frame = std::find_if(frames.begin(), frames.end(), [&](const Frame& x) {
        return x.authority.body.entity == entity && x.flying && !x.quiet && !x.stop;
    });
    KilnVec3 p{};
    if ((!f.waits && frame == frames.end()) || !position_of(entity, p)) return;
    float seconds = 0;
    if (!f.waits && !held && !std::atomic_ref(frame->stores_observed).load(std::memory_order_relaxed)) {
        seconds = frame->seconds;
        const double x = double{frame->velocity.x} * seconds, y = double{frame->velocity.y} * seconds,
                     z = double{frame->velocity.z} * seconds;
        if (std::max({std::abs(x), std::abs(y), std::abs(z)}) > kNoWay) p = {p.x + x, p.y + y, p.z + z};
    }
    out->ahead = p;
    out->ahead_seconds = seconds;
    if (seconds > 0) attitude_next(entity, out->ahead_attitude);
    else attitude_read(entity, out->ahead_attitude);
    out->flags |= KILN_FLIGHT_READING_AHEAD;
}

// Into a whole KilnFlightReading, whatever size the caller has: flight_read cuts it.
KilnResult read_whole(KilnOwner owner, const KilnFlightAuthority* a, KilnFlightReading* out) {
    // Kiln's own followers (the phase event, the gaits) read flights of other mods: nothing is prepared for them.
    const bool look_only = out->flags == static_cast<uint32_t>(KILN_FLIGHT_READING_LOOK_ONLY);
    *out = KilnFlightReading{};
    out->size = sizeof *out;
    out->phase = KILN_FLIGHT_LOST_AUTHORITY;
    out->result = out->take_off = KILN_FLIGHT_UNAVAILABLE;
    out->height = -1;
    unavailable(&out->landing);
    if (!available()) return KILN_OK;
    out->result = out->take_off = KILN_FLIGHT_NO_AUTHORITY;
    out->landing.refusal = KILN_LANDING_NO_AUTHORITY;
    if (!allowed(owner, *a)) {
        if (waits(owner, *a)) {
            out->phase = KILN_FLIGHT_GROUNDED;  // as the take-off says it
            out->result = out->take_off = KILN_FLIGHT_NOT_READY;
            out->landing.refusal = landing_ready ? KILN_LANDING_PENDING : KILN_LANDING_UNAVAILABLE;
        }
        return KILN_OK;
    }
    out->landing.refusal = KILN_LANDING_UNAVAILABLE;

    const KilnEntity entity = a->body.entity;
    out->step = step;
    const auto measured = [out](const FlightVector& v) { out->velocity[0] = v.x, out->velocity[1] = v.y, out->velocity[2] = v.z; };
    FlightVector actual{};
    if (velocity_of(entity, actual)) measured(actual);
    attitude_read(entity, out->attitude);
    uint64_t flags = 0;
    const bool flying = actor_flags(entity, &flags) && (flags & kFlying);
    const auto could_take_off = [&] {
        const void* config = nullptr;
        uint64_t state = 0;
        bool action = false;
        const uint32_t answer = body_answer(entity, &config, &state, &action);
        if (answer != KILN_FLIGHT_ACCEPTED) return answer;
        // In a jump only a take-off at a run can start.
        return static_cast<uint32_t>((state & (kFlying | kGrounded)) || entry_available || in_water(entity)
                                         ? KILN_FLIGHT_ACCEPTED
                                         : KILN_FLIGHT_NOT_READY);
    };
    std::lock_guard lock(flights_mu);
    Flight* f = flight_of(owner, *a);
    if (f && !look_only) f->answers = f->read = true;
    if (f && flown_velocity(*f, actual)) measured(actual);
    if (!f || (flying && over(*f))) {
        // No flight of Kiln's, or one that is over: what the engine says. A body it flies is watched from here on, for its
        // height, its landing answer and kiln.world.
        const bool suspended = flying && body_not_ready(entity);
        out->phase = suspended ? uint32_t{KILN_FLIGHT_SUSPENDED}
                               : flying ? uint32_t{KILN_FLIGHT_AIRBORNE} : uint32_t{KILN_FLIGHT_GROUNDED};
        if (suspended) out->velocity[0] = out->velocity[1] = out->velocity[2] = 0;
        out->result = KILN_FLIGHT_NOT_STARTED;
        out->take_off = could_take_off();
        if (landing_ready) out->landing = KilnLandingCheck{sizeof out->landing, KILN_LANDING_NOT_FLYING, 0, 0, {}, step};
        const Flight* watch = flight_or_watch(owner, *a, flying && !look_only);  // a look starts none
        if (!flying || !watch) return KILN_OK;
        if (landing_ready) landing_answer(*watch, true, KILN_LAND_SETTLE, nullptr, &out->landing);
        out->ground = watch->ground;
        out->height = watch->height;
        tell_contact(*watch, out);
        return KILN_OK;
    }
    tell_contact(*f, out);
    out->phase = static_cast<uint32_t>(f->phase);
    if (landing_ready) landing_answer(*f, flying, KILN_LAND_SETTLE, nullptr, &out->landing);
    if (f->phase == FlightPhase::Airborne) out->landing_broken = f->broken;
    out->take_off = KILN_FLIGHT_NOT_READY;
    out->command_step = f->command_step;
    out->walk = f->walk;
    out->commanded[0] = f->velocity.x, out->commanded[1] = f->velocity.y, out->commanded[2] = f->velocity.z;
    if (f->velocity_order) out->flags |= KILN_FLIGHT_READING_VELOCITY_ORDER;
    bool in_force = false;
    switch (f->phase) {
        case FlightPhase::Grounded:
            out->result = KILN_FLIGHT_NOT_STARTED;
            out->take_off = could_take_off();
            break;
        case FlightPhase::TimedOut:
            out->result = KILN_FLIGHT_NOT_READY;
            if (standing(entity)) {  // in the air: above
                out->phase = KILN_FLIGHT_GROUNDED;
                out->take_off = could_take_off();
            }
            break;
        case FlightPhase::LostAuthority:
            out->result = out->take_off = KILN_FLIGHT_NO_AUTHORITY;
            break;
        case FlightPhase::TakingOff:
            out->result = KILN_FLIGHT_ACCEPTED;
            in_force = true;
            break;
        case FlightPhase::Airborne:
            out->result = f->landing.aborted ? KILN_FLIGHT_LANDING_ABORTED : KILN_FLIGHT_ACCEPTED;
            in_force = true;
            break;
        case FlightPhase::Landing:
        case FlightPhase::Falling:
            out->result = steered_down(*f, flying) ? KILN_FLIGHT_ACCEPTED : KILN_FLIGHT_NOT_READY;
            in_force = true;
            break;
    }
    if (in_force) {
        const bool not_ready = body_not_ready(entity);
        const bool suspended = f->reached_air && not_ready;
        if (suspended) {
            // The server snaps CurrentTransform back to LastTransform every step here: actual movement is zero.
            out->velocity[0] = out->velocity[1] = out->velocity[2] = 0;
            out->commanded[0] = out->commanded[1] = out->commanded[2] = 0;
            if (f->phase == FlightPhase::Airborne || f->phase == FlightPhase::Landing)
                out->phase = KILN_FLIGHT_SUSPENDED;
            out->result = KILN_FLIGHT_NOT_READY;
        } else if (not_ready) {
            out->result = KILN_FLIGHT_NOT_READY;
        }
        out->flags |= KILN_FLIGHT_READING_PROFILE;
        out->mode = f->mode;
        out->profile = {sizeof out->profile, f->mode, f->tuning.horizontal_mps, f->tuning.climb_mps,
                        f->tuning.acceleration_mps2, f->tuning.ceiling_metres, 0, 0};
        if (f->mode == KILN_FLIGHT_MOMENTUM) {
            out->profile.deceleration_mps2 = f->momentum.deceleration_mps2;
            out->profile.turn_degrees_per_second = f->momentum.turn_degrees_per_second;
        }
        if (f->shaped && flight_body_state(nullptr) == KILN_CAP_REASON_NONE) {
            out->body = f->body;
            out->flags |= KILN_FLIGHT_READING_BODY;
        }
        if (f->velocity_order && f->pivoted) {
            std::memcpy(out->pivot, f->pivot, sizeof out->pivot);
            out->flags |= KILN_FLIGHT_READING_PIVOT;
        }
        if (f->velocity_order && f->placed) {
            out->place = f->place;
            out->max_mps = f->place_mps;
            out->flags |= KILN_FLIGHT_READING_PLACE;
        }
        if (flying) {
            out->ground = f->ground;
            out->height = f->height;
            tell_ahead(*f, suspended, out);
        }
    }
    return KILN_OK;
}

}  // namespace

KilnResult flight_read(KilnOwner owner, const KilnFlightAuthority* a, KilnFlightReading* out) {
    no_answer(out);
    // The first builds of 0.2.0-dev.33.28 ended the struct before `body`, later ones before `pivot`; a caller built against
    // one of them gets that much.
    if (!out || out->size < offsetof(KilnFlightReading, body) || !a || a->body.reserved) return KILN_ERR_INVALID_ARGUMENT;
    KilnFlightReading whole{};
    whole.flags = out->flags;
    const KilnResult rc = read_whole(owner, a, &whole);
    if (rc != KILN_OK) return rc;
    const uint32_t size = out->size >= sizeof whole                         ? uint32_t{sizeof whole}
                          : out->size >= offsetof(KilnFlightReading, ahead) ? uint32_t{offsetof(KilnFlightReading, ahead)}
                          : out->size >= offsetof(KilnFlightReading, pivot) ? uint32_t{offsetof(KilnFlightReading, pivot)}
                                                                            : uint32_t{offsetof(KilnFlightReading, body)};
    if (size < sizeof whole) whole.flags &= ~uint32_t{KILN_FLIGHT_READING_AHEAD | KILN_FLIGHT_READING_PLACE};
    if (size < offsetof(KilnFlightReading, ahead)) whole.flags &= ~uint32_t{KILN_FLIGHT_READING_PIVOT};
    if (size <= offsetof(KilnFlightReading, body))
        whole.flags &= ~uint32_t{KILN_FLIGHT_READING_BODY | KILN_FLIGHT_READING_CONTACT};
    whole.size = size;
    std::memcpy(out, &whole, size);
    return KILN_OK;
}

namespace {

// check_landing (start false) and land.
KilnResult landing_call(KilnOwner owner, const KilnFlightAuthority* a, const KilnFlightLanding* l, bool start,
                        KilnLandingCheck* out) {
    no_answer(out);
    if (!a || !out || out->size < sizeof *out || a->body.reserved) return KILN_ERR_INVALID_ARGUMENT;
    if (l && (l->size < sizeof *l || l->style > KILN_LAND_DROP || (l->flags & ~uint32_t{KILN_LAND_AT_SITE}) || l->reserved ||
              ((l->flags & KILN_LAND_AT_SITE) && !(std::isfinite(l->site.x) && std::isfinite(l->site.y) && std::isfinite(l->site.z)))))
        return KILN_ERR_INVALID_ARGUMENT;
    unavailable(out);
    if (!available() || !landing_ready) return KILN_OK;
    if (!allowed(owner, *a)) {
        out->refusal = waits(owner, *a) ? KILN_LANDING_PENDING : KILN_LANDING_NO_AUTHORITY;
        return KILN_OK;
    }
    const uint32_t style = l ? l->style : uint32_t{KILN_LAND_SETTLE};
    const bool drop = style == KILN_LAND_DROP;
    const KilnVec3* site = l && !drop && (l->flags & KILN_LAND_AT_SITE) ? &l->site : nullptr;
    const KilnEntity entity = a->body.entity;
    uint64_t flags = 0;
    const bool flying = actor_flags(entity, &flags) && (flags & kFlying);
    const bool run = style == KILN_LAND_RUNNING;
    KilnVec3 run_site{};
    bool passive = false;
    {
        std::lock_guard lock(flights_mu);
        Flight* f = flight_or_watch(owner, *a, flying);
        if (!f) {
            out->refusal = KILN_LANDING_NOT_FLYING;
            out->step = step;
            return KILN_OK;
        }
        f->answers = true;
        if (site) {
            // A place not asked for before is looked at next; asking keeps it looked at.
            if (std::hypot(site->x - f->chosen_at.x, site->z - f->chosen_at.z) > 0.25 ||
                std::abs(site->y - f->chosen_at.y) > 0.25 || !f->asked) {
                f->chosen_at = *site;
                f->chosen = {};
                f->chosen_new = true;
            }
            f->asked = step;
        }
        if (start && run) {
            // Look in the direction of travel before acquiring the flight. A refusal leaves a watch passive.
            *out = KilnLandingCheck{sizeof *out, quick_refusal(*f, flying, style, site), 0, 0, {}, step};
            if (out->refusal != KILN_LANDING_OK) return KILN_OK;
            LandingEnvelope shape{};
            KilnVec3 p{};
            FlightVector actual{};
            out->refusal = KILN_LANDING_UNAVAILABLE;
            if (!landing_envelope(entity, &shape) || !position_of(entity, p) || !flown_velocity(*f, actual)) return KILN_OK;
            Look ahead{};
            ahead.ground = check_ahead(owner, p, actual, 1.0f / 60, kReachDown + 0.5, &ahead);
            ahead.step = step;
            write_look(ahead, style, out);
            if (out->refusal != KILN_LANDING_OK) return KILN_OK;
            run_site = ahead.surface;
        } else if (drop) drop_answer(*f, flying, out);
        else landing_answer(*f, flying, style, site, out);
        passive = f->passive || over(*f) || (drop && f->phase == FlightPhase::LostAuthority);
    }
    if (!start) return KILN_OK;
    if (out->refusal != KILN_LANDING_OK) return KILN_OK;
    if (passive) {
        // Kiln takes a body the engine flies over, hovering, before it can set it down.
        KilnFlightState state{};
        if (drop) {  // a flight that is lost answers no take-off, but it is no reason to leave the body up there
            std::lock_guard lock(flights_mu);
            if (const Flight* f = flight_of(owner, *a); f && f->phase == FlightPhase::LostAuthority) flights.erase(entity);
        }
        Request take{};
        take.take_off = true;
        const auto rc = begin_flight(owner, a, take, &state);
        if (rc != KILN_OK) return rc;
        if (state.result != KILN_FLIGHT_ACCEPTED) {
            unavailable(out);
            if (state.result == KILN_FLIGHT_NOT_READY) out->refusal = KILN_LANDING_PENDING;
            return KILN_OK;
        }
    }
    std::lock_guard lock(flights_mu);
    Flight* f = flight_of(owner, *a);
    // An action on a body just taken over holds nothing up: the engine leaves flight when it is over.
    if (f && drop && passive && f->phase == FlightPhase::TakingOff) f->reached_air = true, f->phase = FlightPhase::Airborne;
    if (!f) {
        out->refusal = KILN_LANDING_NOT_FLYING;
        return KILN_OK;
    }
    const KilnVec3 at = run ? run_site : out->site;
    if (drop) {
        drop_answer(*f, flying, out);
        if (out->refusal != KILN_LANDING_OK) return KILN_OK;
    } else if (!run && !f->stores.ready(step)) {
        out->refusal = KILN_LANDING_PENDING;  // just taken over: Kiln doesn't steer it yet
        return KILN_OK;
    }
    f->landing = Landing{at, now_ns, now_ns, 0, true, false, false, run, drop};
    f->broken = KILN_LANDING_PENDING;
    f->move = {};
    if (!run && !drop) f->command_step = 0;
    f->phase = FlightPhase::Landing;
    return KILN_OK;
}

}  // namespace

KilnResult flight_check_landing(KilnOwner owner, const KilnFlightAuthority* a, const KilnFlightLanding* l,
                                KilnLandingCheck* out) {
    return landing_call(owner, a, l, false, out);
}

KilnResult flight_land_checked(KilnOwner owner, const KilnFlightAuthority* a, const KilnFlightLanding* l,
                               KilnLandingCheck* out) {
    return landing_call(owner, a, l, true, out);
}

KilnResult flight_cancel_landing(KilnOwner owner, const KilnFlightAuthority* a, KilnFlightState* out) {
    no_answer(out);
    if (!a || !out || out->size < sizeof *out || a->body.reserved) return KILN_ERR_INVALID_ARGUMENT;
    const auto rc = flight_inspect(owner, a, out);
    if (rc != KILN_OK || out->result == KILN_FLIGHT_UNAVAILABLE) return rc;
    if (out->result == KILN_FLIGHT_NO_AUTHORITY) {
        if (waits(owner, *a)) out->phase = KILN_FLIGHT_GROUNDED, out->result = KILN_FLIGHT_NOT_READY;
        return KILN_OK;
    }
    std::lock_guard lock(flights_mu);
    Flight* f = flight_of(owner, *a);
    if (!f) return KILN_OK;
    f->broken = KILN_LANDING_PENDING;
    if (f->phase != FlightPhase::Landing) {
        fill(*f, out);
        return KILN_OK;
    }
    const bool off = !engine_lands(*f);
    if (off) call_off_landing(*f);
    fill(*f, out);
    out->result = off ? KILN_FLIGHT_ACCEPTED : KILN_FLIGHT_NOT_READY;
    return KILN_OK;
}

// Any thread: the ground drive and jump programs ask on workers mid-step.
bool flight_owns_body(KilnEntity entity) {
    if (!available()) return false;
    KilnOwner owner = 0;
    KilnFlightAuthority authority{};
    {
        std::lock_guard lock(flights_mu);
        const auto it = flights.find(entity);
        if (it == flights.end() || it->second.passive || (it->second.running && !it->second.reached_air) ||
            it->second.phase == FlightPhase::Grounded ||
            it->second.phase == FlightPhase::TimedOut || it->second.phase == FlightPhase::LostAuthority ||
            it->second.phase == FlightPhase::Falling) return false;
        owner = it->second.owner;
        authority = it->second.authority;
    }
    return allowed(owner, authority);
}

// Any thread, as flight_owns_body.
bool flight_entering(KilnEntity entity) {
    if (!available()) return false;
    KilnOwner owner = 0;
    KilnFlightAuthority authority{};
    {
        std::lock_guard lock(flights_mu);
        const auto it = flights.find(entity);
        if (it == flights.end() || !it->second.running || it->second.reached_air ||
            it->second.phase != FlightPhase::TakingOff) return false;
        owner = it->second.owner;
        authority = it->second.authority;
    }
    return allowed(owner, authority);
}

void flight_reset_for_test() {
    frame_ready.store(false, std::memory_order_release);
    server_storage.store(0, std::memory_order_release);
    if (const auto* api = kiln::gate::functions::bound(); api && api->unsubscribe) {
        if (active_tap) api->unsubscribe(active_tap);
        if (neutral_tap) api->unsubscribe(neutral_tap);
    }
    active_tap = neutral_tap = 0;
    attitude_reset_for_test();
    contact_reset_for_test();
    if (program && world && world->unregister_program) world->unregister_program(program);
    stores_faulted.store(false, std::memory_order_release);
    {
        std::lock_guard lock(flights_mu);
        flights.clear();
    }
    frames.clear();
    said.clear();
    airborne = nullptr;
    ledger = nullptr;
    noted_in_air.clear();
    attached.clear();
    attach_watch = 0;
    run_available = false;
    ridden_held = false;
    ridden_reported = KILN_CAP_REASON_SESSION;
    ridden_said.clear();
    body_reported = KILN_CAP_REASON_SESSION;
    world = nullptr;
    queries = nullptr;
    caps = nullptr;
    landing_ready = false;
    profiles = nullptr;
    storage_offset = -1;
    program = 0;
    input_slot = -1;
    input_hash = actor_hash = velocity_hash = flying_hash = dynamic_hash = locomotion_hash = 0;
    movement_hash = collider_config_hash = collider_hash = transform_hash = slope_hash = 0;
    input_layout = {};
    registered = false;
    landing_available = false;
    profiles_available = false;
    entry_available = false;
    reported = KILN_CAP_REASON_SESSION;
    epoch = 0;
    step = 0;
    now_ns = 0;
    edge = {};
    box_step = 0;
}

}  // namespace kcc
