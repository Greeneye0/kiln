// SPDX-License-Identifier: MIT
// gate: binder creatureState (taps: rules.resolveActorCollider before/after; creatureFlight.bodySweep shape; world.riderContact sweepHits)
#include "flight_contact.h"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <iterator>
#include <limits>
#include <vector>

#include "flight_attitude.h"
#include "game_functions/creatureFlight.g.h"
#include "game_functions/rules.g.h"
#include "game_functions/world.g.h"
#include "internal.h"
#include "services/kiln_caps.h"

namespace kcc {
namespace {

namespace gf = kiln::gate::functions;
using Step = gf::rules::resolveActorCollider::BeforeEvent;
using StepEnd = gf::rules::resolveActorCollider::AfterEvent;
using ShapeTap = gf::creatureFlight::bodySweep::tap_shape;
using HitsTap = gf::world::riderContact::tap_sweepHits;

constexpr uint64_t kFlying = uint64_t{1} << 39;  // StateFlag.Flying (types_guard.h)
// After kiln.visuals, which hands a body that a mod resized its own config, and before the riders' hook, the last one.
constexpr int32_t kBodyOrder = -500;
constexpr int32_t kHitsOrder = -1000;  // after kiln.world took the creature's own riders out of the list
constexpr uint64_t kMostHits = 4096;   // Kiln's own bound on a hit count before it walks the list
constexpr float kSame = 1e-3f;         // the sweep's frame holds what its descriptor says, within this
constexpr float kLowest = 0.1f;        // kiln-game-value: kept: the shape builder starts the shape no lower above the feet (read: docs/re/flight-body.md); the sweep's place then sets the exact capsule, so a build with another floor changes nothing
constexpr float kShortest = 0.05f;     // kiln-game-value: not a game value: Kiln's shortest axis, so that the game takes the capsule and not the flat cylinder
constexpr float kTouching = std::numeric_limits<float>::epsilon();  // the game's own limit for feet on the ground
constexpr size_t kRowBytes = 64;       // kiln-game-value: not a game value: Kiln's room for a MovementColliderConfig and for a shape descriptor, both checked against it in contact_init

struct Vec {
    float x = 0, y = 0, z = 0;
};
Vec operator+(Vec a, Vec b) { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
Vec operator-(Vec a, Vec b) { return {a.x - b.x, a.y - b.y, a.z - b.z}; }
Vec operator*(Vec a, float s) { return {a.x * s, a.y * s, a.z * s}; }
float dot(Vec a, Vec b) { return a.x * b.x + a.y * b.y + a.z * b.z; }
float length(Vec a) { return std::sqrt(dot(a, a)); }
Vec cross(Vec a, Vec b) { return {a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x}; }
Vec vec(const float (&v)[3]) { return {v[0], v[1], v[2]}; }
void put(float (&out)[3], Vec v) { out[0] = v.x, out[1] = v.y, out[2] = v.z; }
bool finite(Vec v) { return std::isfinite(v.x) && std::isfinite(v.y) && std::isfinite(v.z); }

struct Quat {
    float x = 0, y = 0, z = 0, w = 1;
};
Quat operator*(const Quat& a, const Quat& b) {
    return {a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y, a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
            a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w, a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z};
}
Vec rotate(const Quat& q, Vec v) {
    const Vec u{q.x, q.y, q.z};
    const Vec t = cross(u, v) * 2;
    return v + t * q.w + cross(u, t);
}

template <typename T>
T at(const void* base, int64_t offset) {
    T value;
    std::memcpy(&value, static_cast<const uint8_t*>(base) + offset, sizeof value);
    return value;
}
template <typename T>
void set(void* base, int64_t offset, const T& value) {
    std::memcpy(static_cast<uint8_t*>(base) + offset, &value, sizeof value);
}

struct Hit {
    bool found = false;
    float fraction = 1, into = 0;  // how far along the pass, and the speed into the surface, m/s
    Vec normal{}, position{};
    KilnEntity entity = 0;
    int voxel = -1;  // -1: the search noted none
};

// A creature the hooks look out for in this step. One worker moves a creature, and the step ends before the next Pre.
struct Followed {
    KilnEntity entity = 0;
    bool shaped = false, read = false;
    // The body for the game's sweep: the pose's rotation takes +Y to the capsule's axis, `foot` is the axis' lower end
    // in that rotation's own space, `middle` the capsule's middle from the creature's origin in the world's axes.
    Quat pose{};
    Vec foot{}, middle{};
    float radius = 0, axis = 0;
    float width = 0, height = 0, bottom = 0;  // an upright shape as large, for the step's config
    FlightVector velocity{}, turn{};
    Hit hit{};
};

// The movement step this thread is inside, when it is a followed creature's.
struct Now {
    const void* slots = nullptr;
    Followed* body = nullptr;
    bool shaped = false;     // it flies, and the step got the body's config
    bool has_centre = false, jump = false;
    Vec centre{};            // of the shape in the cast that runs; `jump`: it is the step's third shape
    bool has_pass = false;
    Vec start{}, end{};      // of the slide pass that runs
    Hit pass{};              // the nearest in it
};
struct Handed {
    alignas(16) uint8_t config[kRowBytes];
    alignas(16) uint8_t shape[kRowBytes];
    const void* row[2];
};
thread_local Now t_now;
thread_local Handed t_handed;

// Written by contact_init, before the hooks that read them exist.
const KilnWorldApi* world = nullptr;
uint32_t collider_hash = 0, velocity_hash = 0, actor_hash = 0;
bool results_known = false;
struct Offsets {
    int64_t capsule, poses, foot, rotation, radius, axis, pose_rotation, pose_bytes, width, height, bytes;
    int64_t count, stride, entity, fraction, fraction_set, normal, position, voxel, voxel_set;
};
Offsets of{};

// Tick thread, but for what the hooks read behind `following`.
uint64_t epoch = 0, step = 0, last_step = 0;
std::vector<Followed> now, last;
std::atomic<uint32_t> following{0};
std::atomic<uintptr_t> server_storage{0};
bool body_known = false, hits_known = false;  // this build has the places
bool step_tried = false, hits_tried = false;
uint32_t body_reason = KILN_CAP_REASON_SESSION;
std::string body_why;
std::atomic<bool> body_faulted{false}, hook_lost{false};
// Casts whose frame isn't what their descriptor says stay the game's. The first is kept for the log; that many of them
// in a row, with not one as Kiln knows it in between, are another game's sweep.
constexpr uint32_t kMostOdd = 128;
struct Odd {
    const char* what = "";
    float found = 0, expected = 0, width = 0, height = 0, middle = 0;
};
enum class OddLog { None, Taken, Ready, Told };
Odd first_odd;  // written by the one cast that took it, read once it is Ready
std::atomic<OddLog> odd_log{OddLog::None};
std::atomic<uint32_t> odd_in_a_row{0};
gf::Subscription step_sub, end_sub, shape_sub, hits_sub;

KilnStr str(const char* text) { return {text, std::strlen(text)}; }

struct Named {
    const char* name;
    int64_t Offsets::* to;
};
constexpr Named kBodyConstants[] = {
    {"creature-flight/sweep.capsule", &Offsets::capsule},       {"creature-flight/sweep.poses", &Offsets::poses},
    {"creature-flight/capsule.offset", &Offsets::foot},         {"creature-flight/capsule.rotation", &Offsets::rotation},
    {"creature-flight/capsule.radius", &Offsets::radius},       {"creature-flight/capsule.length", &Offsets::axis},
    {"creature-flight/pose.rotation", &Offsets::pose_rotation}, {"creature-flight/pose.bytes", &Offsets::pose_bytes},
    {"creature-flight/shape.width", &Offsets::width},           {"creature-flight/shape.height", &Offsets::height},
    {"creature-flight/shape.bytes", &Offsets::bytes},
};
constexpr Named kHitConstants[] = {
    {"world/riderContact.hits", &Offsets::count},          {"queries/hit.stride", &Offsets::stride},
    {"queries/hit.entity", &Offsets::entity},              {"creature-flight/hit.fraction", &Offsets::fraction},
    {"creature-flight/hit.fraction_set", &Offsets::fraction_set},
    {"creature-flight/hit.normal", &Offsets::normal},      {"creature-flight/hit.position", &Offsets::position},
    {"creature-flight/hit.voxel", &Offsets::voxel},        {"creature-flight/hit.voxel_set", &Offsets::voxel_set},
    {"creature-flight/sweep.poses", &Offsets::poses},      {"creature-flight/pose.bytes", &Offsets::pose_bytes},
};

template <size_t N>
bool read_constants(const Named (&names)[N]) {
    for (const auto& n : names)
        if (g_api->constant(str(n.name), &(of.*n.to)) != KILN_OK || of.*n.to < 0) return false;
    return true;
}

Followed* followed(KilnEntity entity) {
    if (!following.load(std::memory_order_acquire)) return nullptr;
    const auto it = std::find_if(now.begin(), now.end(), [entity](const Followed& f) { return f.entity == entity; });
    return it == now.end() ? nullptr : &*it;
}

bool in_server_world(const void* ctx) {
    const uintptr_t storage = server_storage.load(std::memory_order_acquire);
    const auto job = at<uintptr_t>(ctx, 0);
    return storage && job && at<uintptr_t>(reinterpret_cast<const void*>(job), 0) == storage;
}

bool flying(const void* slots) {
    const auto actor = at<uintptr_t>(slots, 0);  // the step's first slot: the creature's Actor
    return actor && (at<uint64_t>(reinterpret_cast<const void*>(actor), g_layout.actor_state) & kFlying);
}

// Hands the step a config whose upright shape is as large as the body. The template's own stays what it is, and the
// step's ground ray goes on reading that one.
bool hand_config(Step& event) {
    const auto config = event.arg5 ? at<uintptr_t>(event.arg5, sizeof(void*)) : 0;  // {Locomotion*, the config*}
    if (!config) return false;
    const Followed& body = *t_now.body;
    std::memcpy(t_handed.config, reinterpret_cast<const void*>(config), g_layout.config_size);
    // kiln-game-value: kept: the shape builder takes 5 mm off the width and the height (read: docs/re/flight-body.md); the sweep's place then sets the exact size, so a build that takes another amount changes nothing
    constexpr float builder_margin = 0.005f;
    set(t_handed.config, g_layout.config_width, body.width + builder_margin);
    set(t_handed.config, g_layout.config_height, body.bottom + body.height + builder_margin);
    set(t_handed.config, g_layout.step_voxels, body.bottom);
    set(t_handed.config, g_layout.step_props, body.bottom);
    t_handed.row[0] = at<const void*>(event.arg5, 0);
    t_handed.row[1] = t_handed.config;
    event.arg5 = t_handed.row;
    return true;
}

// Runs for every creature's step once a flight needed it: with nobody followed it is the one read in front.
void step_begins(Step& event) {
    t_now = {};  // a step whose return Kiln never saw leaves nothing for this one
    if (!following.load(std::memory_order_acquire) || !event.ctx || !event.writeSlots || !in_server_world(event.ctx)) return;
    KilnEntity entity = 0;
    if (!gf::world::currentEntityId::call(g_owner, event.ctx, &entity).ok() || !entity) return;
    Followed* body = followed(entity);
    if (!body) return;
    t_now.slots = event.writeSlots;
    t_now.body = body;
    // On foot, and from the step on that lands it, the creature has its usual shape.
    t_now.shaped = body->shaped && !body_faulted.load(std::memory_order_relaxed) && flying(event.writeSlots) && hand_config(event);
}

// Of the passes of a step the hardest hit counts.
void end_pass() {
    Hit& hardest = t_now.body->hit;
    if (t_now.pass.found && (!hardest.found || t_now.pass.into > hardest.into)) hardest = t_now.pass;
    t_now.pass = {};
}

void step_ends(const StepEnd& event) {
    if (!t_now.body || t_now.slots != event.writeSlots) return;
    end_pass();
    t_now = {};
}

bool same(float a, float b) { return std::abs(a - b) <= kSame; }
// How far a rotation is from none, by its component that differs most.
float turned(const Quat& q) { return std::max({std::abs(q.x), std::abs(q.y), std::abs(q.z), std::abs(q.w - 1)}); }

void odd_cast(const Odd& odd) {
    auto none = OddLog::None;
    if (odd_log.compare_exchange_strong(none, OddLog::Taken, std::memory_order_acq_rel)) {
        first_odd = odd;
        odd_log.store(OddLog::Ready, std::memory_order_release);
    }
    if (odd_in_a_row.fetch_add(1, std::memory_order_relaxed) + 1 >= kMostOdd) body_faulted.store(true, std::memory_order_release);
}

// Before each cast of the sweep: its upright shape and both poses are on its frame, made from the descriptor.
void cast_begins(ShapeTap::ModifyEvent& event) {
    if (!t_now.body || !event.shape || !event.frameBase) return;
    const auto centre = at<Vec>(event.shape, 0);
    t_now.centre = centre;
    t_now.has_centre = true;
    // The float after the height is how far above the feet the shape begins, never 0 for the two shapes of the body: at least
    // the 0.1 m the builder adds to how deep the creature stands in the ground, which the game keeps at 0 or more. The step's
    // third shape has none: a jump's, 0.6 m tall around the shins, as wide as the body. It isn't the body.
    t_now.jump = at<float>(event.shape, of.height + static_cast<int64_t>(sizeof(float))) == 0;
    if (t_now.jump || !t_now.shaped || body_faulted.load(std::memory_order_relaxed)) return;
    auto* frame = static_cast<uint8_t*>(event.frameBase);
    uint8_t* capsule = frame + of.capsule;
    uint8_t* end = frame + of.poses;
    uint8_t* start = end + of.pose_bytes;
    const float width = at<float>(event.shape, of.width), height = at<float>(event.shape, of.height);
    const float radius = at<float>(capsule, of.radius);
    const auto foot = at<Vec>(capsule, of.foot);
    // What the descriptor says stands on the frame, where Kiln takes it to be. Into a cast where it doesn't nothing is written.
    if (!(height > width)) return odd_cast({"height", height, width, width, height, centre.y});  // a flat cylinder, not a capsule
    const struct {
        const char* what;
        float found, expected;
    } looks[] = {
        {"radius", radius, width / 2},
        {"length", at<float>(capsule, of.axis), height - width},
        {"foot.x", foot.x, 0},
        {"foot.y", foot.y, centre.y - height / 2 + radius},
        {"foot.z", foot.z, 0},
        {"rotation", turned(at<Quat>(capsule, of.rotation)), 0},
        {"end pose's rotation", turned(at<Quat>(end, of.pose_rotation)), 0},
        {"start pose's rotation", turned(at<Quat>(start, of.pose_rotation)), 0},
    };
    for (const auto& look : looks)
        if (!same(look.found, look.expected)) return odd_cast({look.what, look.found, look.expected, width, height, centre.y});
    if (odd_in_a_row.load(std::memory_order_relaxed)) odd_in_a_row.store(0, std::memory_order_relaxed);
    const Followed& body = *t_now.body;
    set(capsule, of.foot, body.foot);
    set(capsule, of.radius, body.radius);
    set(capsule, of.axis, body.axis);
    // The search turns the shape by the end pose's rotation and takes no other one from the shape itself.
    set(end, of.pose_rotation, body.pose);
    set(start, of.pose_rotation, body.pose);
    // The sweep reads the masks and, for its hit filter, the centre from the descriptor again: from a copy, because the
    // step uses its own for more casts.
    std::memcpy(t_handed.shape, event.shape, static_cast<size_t>(of.bytes));
    set(t_handed.shape, 0, body.middle);
    t_now.centre = body.middle;
    event.shape = t_handed.shape;
}

// The hits of one cast, before the game walks them. The terrain and the props are cast one after the other in each slide
// pass, with the same two poses.
void cast_hits(const HitsTap::Event& event) {
    if (!t_now.body || !t_now.body->read || !event.frameBase) return;
    // The game asks a jump's cast only for a ledge to step onto and moves on as if it had hit nothing when there is none. When
    // there is one it notes the normal, and that alone is the contact.
    if (t_now.jump) return;
    const auto* frame = static_cast<const uint8_t*>(event.frameBase);
    const auto* data = at<const uint8_t*>(frame, of.count - static_cast<int64_t>(sizeof(void*)));
    const auto count = at<uint64_t>(frame, of.count);
    const auto end = at<Vec>(frame, of.poses), start = at<Vec>(frame, of.poses + of.pose_bytes);
    if (!t_now.has_pass || std::memcmp(&end, &t_now.end, sizeof end) || std::memcmp(&start, &t_now.start, sizeof start)) {
        end_pass();
        t_now.has_pass = true;
        t_now.start = start, t_now.end = end;
    }
    if (!data || count > kMostHits) return;
    const auto& v = t_now.body->velocity;
    const Vec velocity{v.x, v.y, v.z};
    for (uint64_t i = 0; i < count; ++i, data += of.stride) {
        Hit hit;
        hit.normal = at<Vec>(data, of.normal);
        hit.position = at<Vec>(data, of.position);
        if (at<uint8_t>(data, of.fraction_set)) hit.fraction = at<float>(data, of.fraction);
        hit.into = -dot(hit.normal, velocity);
        if (!finite(hit.normal) || !finite(hit.position) || !(hit.into > 0)) continue;
        // As the game's own filter: a surface behind the shape's middle doesn't count.
        if (t_now.has_centre &&
            dot(hit.position - (start + (end - start) * hit.fraction + t_now.centre), hit.normal) > 0) continue;
        const Hit& nearest = t_now.pass;
        if (nearest.found && (hit.fraction > nearest.fraction ||
                              (hit.fraction == nearest.fraction && hit.into <= nearest.into))) continue;
        hit.found = true;
        hit.entity = at<KilnEntity>(data, of.entity);
        if (at<uint8_t>(data, of.voxel_set)) hit.voxel = at<uint8_t>(data, of.voxel);
        t_now.pass = hit;
    }
}

void lost(KilnHandle) {
    hook_lost.store(true, std::memory_order_relaxed);
    body_faulted.store(true, std::memory_order_release);
}

// The step's entry and return, and the shape's place: for a body and for the hits alike.
void arm_step() {
    if (step_tried) return;
    step_tried = true;
    step_sub = gf::rules::resolveActorCollider::before(g_owner, &step_begins, kBodyOrder, 0, "creature-flight/step", &lost);
    end_sub = gf::rules::resolveActorCollider::after(g_owner, &step_ends, 0, 0, "creature-flight/step-end", &lost);
    if (step_sub && end_sub) shape_sub = ShapeTap::modify(g_owner, &cast_begins, 0, 0, "creature-flight/shape", &lost);
    if (shape_sub) return;
    step_sub.reset();
    end_sub.reset();
    lost(0);
    logf(KILN_LOG_WARN, "a flight can't have a body of its own, and what a flying creature hit has no kind: the movement "
                        "step can't be hooked on this game build");
}

void arm_hits() {
    if (hits_tried || !step_sub) return;
    hits_tried = true;
    hits_sub = HitsTap::observe(g_owner, &cast_hits, kHitsOrder, 0, "creature-flight/hits");
    if (!hits_sub) logf(KILN_LOG_WARN, "what a flying creature hit has no kind: its sweep's hits can't be read on this game build");
}

struct Surface {
    uint32_t kind = KILN_FLIGHT_CONTACT_UNKNOWN;
    KilnEntity entity = 0;
};
Surface surface_of(KilnEntity entity, int voxel) {
    if (!entity) {
        // kiln-game-value: kept: voxel types 1 to 127 are terrain and 128 to 255 building materials, one byte of a cell (docs/re/building.md, read and checked against the game's tables); no field of the game holds the border
        constexpr int first_building = 128;
        if (voxel <= 0) return {};
        return {voxel < first_building ? uint32_t{KILN_FLIGHT_CONTACT_TERRAIN} : uint32_t{KILN_FLIGHT_CONTACT_BUILDING}, 0};
    }
    if (entity < kFirstBodyId) return {KILN_FLIGHT_CONTACT_PLAYER, entity};
    if (world->component(entity, actor_hash, nullptr)) return {KILN_FLIGHT_CONTACT_CREATURE, entity};
    return world->exists(entity) ? Surface{KILN_FLIGHT_CONTACT_PROP, entity} : Surface{};
}

}  // namespace

bool valid_flight_body(const KilnFlightBody& body) {
    constexpr float reach = 16, thinnest = 0.05f, thickest = 8;
    for (const auto& end : {vec(body.from), vec(body.to)})
        for (const float n : {end.x, end.y, end.z})
            if (!(std::abs(n) <= reach)) return false;  // not finite fails too
    return body.radius >= thinnest && body.radius <= thickest && !body.reserved;
}

void contact_init(const KilnWorldApi* w, bool body_layout, bool contact_layout, bool body_held) {
    world = w;
    collider_hash = w->component_hash(str("MovementCollider"));
    velocity_hash = w->component_hash(str("Velocity"));
    actor_hash = w->component_hash(str("Actor"));
    results_known = contact_layout && collider_hash && velocity_hash && actor_hash && w->exists;
    const bool places = g_api->feature(str("creature_flight.body_sweep")) && read_constants(kBodyConstants) &&
                        of.bytes <= static_cast<int64_t>(kRowBytes);
    body_known = places && body_layout && !body_held && g_layout.config_size <= kRowBytes;
    hits_known = places && results_known && g_api->feature(str("creature_flight.contact_hits")) &&
                 read_constants(kHitConstants) && of.count >= static_cast<int64_t>(sizeof(void*));
    body_reason = body_known ? KILN_CAP_REASON_NONE : body_held ? KILN_CAP_REASON_POLICY : KILN_CAP_REASON_SYMBOL_MISSING;
    body_why = body_known ? std::string()
               : body_held ? std::string("a flight's own body is held by capability policy")
                           : std::string("this game build doesn't have the places a flight's own body needs: creatures fly "
                                         "with the shape they have on foot");
}

void contact_pre(uint64_t next_epoch, uint64_t next_step) {
    following.store(0, std::memory_order_release);
    last.swap(now);
    now.clear();
    last_step = step;
    step = next_step;
    if (next_epoch != epoch) last.clear();
    epoch = next_epoch;
    if (odd_log.load(std::memory_order_acquire) == OddLog::Ready) {
        const Odd& o = first_odd;
        logf(KILN_LOG_WARN, "a cast of a flying creature's sweep isn't as Kiln knows it and stays the game's: %s is %.4f, expected "
                            "%.4f (shape %.3f wide, %.3f tall, its middle %.3f above the feet); told once",
             o.what, o.found, o.expected, o.width, o.height, o.middle);
        odd_log.store(OddLog::Told, std::memory_order_relaxed);
    }
    if (body_faulted.load(std::memory_order_acquire) && body_reason == KILN_CAP_REASON_NONE) {
        body_reason = KILN_CAP_REASON_FAULTED;
        body_why = hook_lost.load(std::memory_order_relaxed)
                       ? "Kiln's hook in the movement step is gone: creatures fly with the shape they have on foot"
                       : "the game's sweep isn't as Kiln knows it: creatures fly with the shape they have on foot";
        logf(KILN_LOG_WARN, "a flight's own body is off: %s", body_why.c_str());
    }
}

bool contact_take(KilnEntity entity, KilnFlightContact* out) {
    if (!results_known || !last_step) return false;
    const auto it = std::find_if(last.begin(), last.end(), [entity](const Followed& f) { return f.entity == entity; });
    if (it == last.end() || !it->read) return false;
    uint32_t n = 0;
    const auto* collider = static_cast<const uint8_t*>(world->component(entity, collider_hash, &n));
    const auto& l = g_layout;
    const uint32_t need = std::max({l.collider_result_set, l.collider_enabled, l.has_ground, l.has_hit,
                                    l.ground_voxel}) + 1;
    if (!collider || n < need || !collider[l.collider_enabled] || !collider[l.collider_result_set]) return false;

    // The game's own answers: the shape was stopped or turned, and the ray under the feet stands on something.
    const Vec before{it->velocity.x, it->velocity.y, it->velocity.z};  // the whole way of the step, a turn's part too
    KilnFlightContact contact{};
    float hardest = 0;
    bool any = false;
    if (collider[l.has_hit]) {
        any = true;
        if (it->hit.found) {
            const Surface s = surface_of(it->hit.entity, it->hit.voxel);
            contact.kind = s.kind, contact.entity = s.entity;
            contact.flags = KILN_FLIGHT_CONTACT_POSITION;
            contact.position = {it->hit.position.x, it->hit.position.y, it->hit.position.z};
            put(contact.normal, it->hit.normal);
            hardest = it->hit.into;
        } else {
            const auto normal = at<Vec>(collider, l.hit_normal);
            const float size = length(normal);
            if (!std::isfinite(size) || size < kSame) return false;
            put(contact.normal, normal * (1 / size));
            hardest = -dot(vec(contact.normal), before);
        }
    }
    const float distance = at<float>(collider, l.collider_ground_distance);
    if (collider[l.has_ground] && distance < kTouching) {
        const auto normal = at<Vec>(collider, l.ground_normal);
        const float into = -dot(normal, before);
        KilnVec3 feet{};
        if (finite(normal) && into > 0 && (!any || into > hardest)) {
            any = true;
            const Surface s = surface_of(at<KilnEntity>(collider, l.ground_entity), collider[l.ground_voxel]);
            contact = {};
            contact.kind = s.kind, contact.entity = s.entity;
            put(contact.normal, normal);
            if (world->position(entity, &feet) == KILN_OK) contact.position = feet, contact.flags = KILN_FLIGHT_CONTACT_POSITION;
        }
    }
    if (!any) return false;
    contact.step = last_step;
    put(contact.before, before - Vec{it->turn.x, it->turn.y, it->turn.z});
    if (const void* velocity = world->component(entity, velocity_hash, &n); velocity && n == sizeof contact.after) {
        FlightVector after{};
        static_assert(sizeof after == sizeof contact.after);
        std::memcpy(&after, velocity, sizeof after);
        after = without_turn(after, {it->velocity, it->turn});
        std::memcpy(contact.after, &after, sizeof after);
    }
    *out = contact;
    return true;
}

void contact_follow(const InTheAir& creature) {
    Followed f;
    f.entity = creature.entity;
    f.velocity = creature.velocity;
    f.read = creature.read && results_known;
    f.shaped = creature.body && body_reason == KILN_CAP_REASON_NONE && unit_rotation(creature.rotation);
    if (f.shaped) {
        Quat attitude;
        std::memcpy(&attitude, creature.rotation, sizeof attitude);
        Vec foot = vec(creature.body->from), top = vec(creature.body->to);
        if (foot.y > top.y) std::swap(foot, top);  // the axis goes up, so the turn from +Y to it is never a half one
        f.radius = creature.body->radius;
        const Vec middle = (foot + top) * 0.5f;
        const float apart = length(top - foot);
        const Vec up = apart > kSame ? (top - foot) * (1 / apart) : Vec{0, 1, 0};
        f.axis = std::max(apart, kShortest);
        const float w = 1 + up.y, size = std::sqrt(up.z * up.z + up.x * up.x + w * w);
        const Quat lean{up.z / size, 0, -up.x / size, w / size};
        f.pose = attitude * lean;
        f.foot = rotate({-lean.x, -lean.y, -lean.z, lean.w}, middle - up * (f.axis / 2));
        f.middle = rotate(attitude, middle);
        f.width = 2 * f.radius;
        f.height = f.axis + f.width;
        f.bottom = std::max(middle.y - f.height / 2, kLowest);
    }
    if (f.shaped || f.read) now.push_back(f);
}

void contact_commit(uintptr_t storage) {
    if (now.empty() || !storage) return;
    const bool shaped = std::any_of(now.begin(), now.end(), [](const Followed& f) { return f.shaped; });
    const bool read = hits_known && std::any_of(now.begin(), now.end(), [](const Followed& f) { return f.read; });
    if (shaped || read) arm_step();
    if (read) arm_hits();
    server_storage.store(storage, std::memory_order_release);
    following.store(static_cast<uint32_t>(now.size()), std::memory_order_release);
}

void contact_moves(KilnEntity entity, const FlightVector& velocity, const FlightVector& turn) {
    if (Followed* body = followed(entity)) body->velocity = velocity, body->turn = turn;
}

uint32_t flight_body_state(std::string* why) {
    if (why) *why = body_why;
    return body_reason;
}

void contact_reset_for_test() {
    following.store(0);
    hits_sub.reset();
    shape_sub.reset();
    end_sub.reset();
    step_sub.reset();
    world = nullptr;
    collider_hash = velocity_hash = actor_hash = 0;
    results_known = body_known = hits_known = step_tried = hits_tried = false;
    of = {};
    epoch = step = last_step = 0;
    now.clear();
    last.clear();
    server_storage.store(0);
    body_reason = KILN_CAP_REASON_SESSION;
    body_why.clear();
    body_faulted.store(false);
    hook_lost.store(false);
    odd_log.store(OddLog::None);
    odd_in_a_row.store(0);
    t_now = {};
}

}  // namespace kcc
