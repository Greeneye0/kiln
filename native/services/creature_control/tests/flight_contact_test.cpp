// SPDX-License-Identifier: MIT
// A flight's own collision body and what a flying creature hit: the production hooks and taps over the real dispatcher,
// with a stand-in for the game's movement step. It makes the upright shape from the step's config, puts it with both poses
// on the sweep's frame, and then reads shape, poses, masks, centre and hits the way the game's sweep does.
#include <array>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <functional>
#include <limits>
#include <map>
#include <string>
#include <vector>

#include "../../rules/tests/stubs/fake_gf.h"
#include "flight_attitude.h"
#include "flight_contact.h"
#include "game_functions/creatureFlight.g.h"
#include "game_functions/rules.g.h"
#include "game_functions/world.g.h"
#include "internal.h"
#include "services/kiln_caps.h"

namespace gf = kiln::gate::functions;

namespace kcc {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 77;
Broker* g_broker = nullptr;
Layout g_layout{};
int g_logged = 0;
std::string g_log;  // the last line
void logf(int32_t, const char* format, ...) {
    ++g_logged;
    char line[512];
    va_list args;
    va_start(args, format);
    std::vsnprintf(line, sizeof line, format, args);
    va_end(args);
    g_log = line;
}
bool world_stopping(uint64_t) { return false; }
}  // namespace kcc

namespace {
using namespace kcc;
using ShapeTap = gf::creatureFlight::bodySweep::tap_shape;
using HitsTap = gf::world::riderContact::tap_sweepHits;

constexpr KilnEntity kHorse = 5000, kOther = 5001, kRock = 5002, kPlayer = 16;
constexpr uint64_t kGrounded = 1, kFlying = uint64_t{1} << 39;

int checks = 0, failures = 0;
void check(bool ok, const char* what, int line) {
    ++checks;
    if (ok) return;
    ++failures;
    std::fprintf(stderr, "FAIL %d: %s\n", line, what);
}
#define CHECK(expr) check((expr), #expr, __LINE__)

struct V {
    float x = 0, y = 0, z = 0;
};
struct Q {
    float x = 0, y = 0, z = 0, w = 1;
};
V add(V a, V b) { return {a.x + b.x, a.y + b.y, a.z + b.z}; }
bool close(V a, V b, float by = 1e-4f) { return std::hypot(a.x - b.x, a.y - b.y, a.z - b.z) <= by; }
bool close(const float (&a)[3], V b) { return close(V{a[0], a[1], a[2]}, b); }
Q about(char axis, double degrees) {
    const double half = degrees * 3.14159265358979323846 / 360;
    const float s = static_cast<float>(std::sin(half)), c = static_cast<float>(std::cos(half));
    return axis == 'x' ? Q{s, 0, 0, c} : axis == 'y' ? Q{0, s, 0, c} : Q{0, 0, s, c};
}
Q mul(const Q& a, const Q& b) {
    return {a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y, a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
            a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w, a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z};
}
// By the matrix, so that it isn't the production code's own formula.
V turn(const Q& q, V v) {
    const float xx = q.x * q.x, yy = q.y * q.y, zz = q.z * q.z, xy = q.x * q.y, xz = q.x * q.z, yz = q.y * q.z;
    const float wx = q.w * q.x, wy = q.w * q.y, wz = q.w * q.z;
    return {(1 - 2 * (yy + zz)) * v.x + 2 * (xy - wz) * v.y + 2 * (xz + wy) * v.z,
            2 * (xy + wz) * v.x + (1 - 2 * (xx + zz)) * v.y + 2 * (yz - wx) * v.z,
            2 * (xz - wy) * v.x + 2 * (yz + wx) * v.y + (1 - 2 * (xx + yy)) * v.z};
}

// ---- the game ----

struct Config {
    float width = 1, height = 1.1f, step_voxels = 0.85f, step_props = 0.55f;
    uint8_t rest[16]{1, 2, 3};
};
static_assert(sizeof(Config) == 32);
Config g_template;
const void* g_row[2]{&g_template, &g_template};

struct Job {
    uint8_t* storage;
};
struct Ctx {
    const Job* job;
    KilnEntity entity;
};
uint8_t g_server[16]{}, g_client[16]{};
const Job g_server_job{g_server}, g_client_job{g_client};

struct GameHit {
    KilnEntity entity = 0;
    V normal{}, position{};
    float fraction = -1;  // below 0: not set
    int voxel = -1;
};
// One cast as the game sees it after Kiln's place: what it searches with, and the shape's centre for its hit filter.
struct Cast {
    bool capsule = false;
    V foot, top;  // the axis in the world, at the end pose
    float radius = 0, height = 0;
    V centre;
    uint32_t mask = 0;
};
std::vector<Cast> g_casts;
std::vector<std::vector<GameHit>> g_found;  // by cast of the step; none: no hits
int g_passes = 1;
V g_from{10, 50, 10}, g_way{0, 0, 0.5f};
bool g_jump_shape = false;    // the step also casts the small shape around the feet
float g_frame_noise = 0;      // the frame holds another radius than the descriptor says
const void* g_seen_config = nullptr;
int g_lookups = 0;
bool g_aligned = true;

struct alignas(16) Shape {
    float centre[4];
    float width, height, step;
    uint32_t mask, layer, flags;
};
static_assert(sizeof(Shape) == 48);  // 40 bytes and the padding of its alignment

Shape build(const Config& c, float step, uint32_t mask) {
    Shape s{};
    s.width = c.width - 0.005f;
    s.step = std::max(step, 0.1f);
    s.height = std::max(c.height - 0.005f - s.step, 0.25f);
    s.centre[1] = s.step + s.height * 0.5f - 0.005f;
    s.centre[3] = 7;
    s.mask = mask;
    return s;
}

void cast(const Shape& shape, V from, V to) {
    alignas(16) static uint8_t frame[0x1d00];
    std::memset(frame, 0, sizeof frame);
    const auto put = [&](int at, const auto& value) { std::memcpy(frame + at, &value, sizeof value); };
    const bool capsule = shape.height > shape.width;
    if (capsule) {
        const float radius = shape.width * 0.5f;
        put(0x40 + 8, V{0, shape.centre[1] - shape.height * 0.5f + radius, 0});
        put(0x40 + 0x14, Q{});
        put(0x40 + 0x50, radius + g_frame_noise);
        put(0x40 + 0x54, shape.height - radius * 2);
    }
    put(0x140, to), put(0x14c, 1.0f), put(0x150, Q{});
    put(0x160, from), put(0x16c, 1.0f), put(0x170, Q{});
    KilnRegisters regs{};
    regs.rbp = reinterpret_cast<uintptr_t>(frame);
    regs.r15 = reinterpret_cast<uintptr_t>(&shape);
    const KilnRegisters in = regs;
    ShapeTap::trigger_for_test(regs);
    CHECK(regs.rbp == in.rbp && regs.rax == in.rax && regs.rcx == in.rcx);

    const auto get = [&](int at, auto& value) { std::memcpy(&value, frame + at, sizeof value); };
    Cast seen;
    seen.capsule = capsule;
    V end, foot;
    Q rotation, start_rotation;
    float axis = 0;
    get(0x140, end), get(0x150, rotation), get(0x170, start_rotation);
    CHECK(!std::memcmp(&rotation, &start_rotation, sizeof rotation) && close(end, to));
    get(0x40 + 8, foot), get(0x40 + 0x50, seen.radius), get(0x40 + 0x54, axis);
    seen.foot = add(end, turn(rotation, foot));
    seen.top = add(end, turn(rotation, add(foot, V{0, axis, 0})));
    seen.height = axis + 2 * seen.radius;
    const auto* descriptor = reinterpret_cast<const Shape*>(regs.r15);
    g_aligned &= regs.r15 % 16 == 0;
    seen.centre = {descriptor->centre[0], descriptor->centre[1], descriptor->centre[2]};
    seen.mask = descriptor->mask;
    CHECK(descriptor->layer == shape.layer && descriptor->flags == shape.flags);

    std::vector<uint8_t> list;
    const auto& found = g_casts.size() < g_found.size() ? g_found[g_casts.size()] : std::vector<GameHit>{};
    list.assign(104 * (found.size() + 1), 0xee);
    for (size_t i = 0; i < found.size(); ++i) {
        uint8_t* hit = list.data() + i * 104;
        const auto store = [&](int at, const auto& value) { std::memcpy(hit + at, &value, sizeof value); };
        store(4, found[i].entity), store(0xc, found[i].position), store(0x18, found[i].normal);
        store(0x4c, found[i].fraction);
        hit[0x50] = found[i].fraction >= 0;
        hit[0x64] = static_cast<uint8_t>(found[i].voxel);
        hit[0x65] = found[i].voxel >= 0;
    }
    const uint8_t* data = list.data();
    const uint64_t count = found.size();
    put(0x1c40, data), put(0x1c48, count);
    HitsTap::trigger_for_test(regs);
    g_casts.push_back(seen);
}

void game_step(void*, void*, void*, void*, void* row, void*, void*, void*, void*) {
    g_seen_config = static_cast<const void* const*>(row)[1];
    CHECK(static_cast<const void* const*>(row)[0] == g_row[0]);
    Config config;
    std::memcpy(&config, g_seen_config, sizeof config);
    CHECK(!std::memcmp(config.rest, g_template.rest, sizeof config.rest));
    const Shape terrain = build(config, config.step_voxels, 1), props = build(config, config.step_props, 6);
    if (g_jump_shape) {
        // As the game builds it (server 0x3b010): 0.6 m tall, its middle 0.6 m up, no step height, as wide as the config.
        Shape shins{};
        shins.centre[1] = 0.6f;
        shins.width = config.width - 0.005f, shins.height = 0.6f;
        shins.mask = 0x29;
        cast(shins, g_from, add(g_from, g_way));
    }
    V from = g_from;
    for (int pass = 0; pass < g_passes; ++pass) {
        const V to = add(from, g_way);
        cast(terrain, from, to);
        cast(props, from, to);
        from = to;
    }
}

gf::CallResult<void*> entity_id(void* ctx, void* out) {
    ++g_lookups;
    *static_cast<uint32_t*>(out) = static_cast<Ctx*>(ctx)->entity;
    return {KILN_OK, out};
}

// ---- kiln.world and the core ----

struct Creature {
    std::array<uint8_t, 0xc00> actor{};
    std::array<uint8_t, 84> collider{};
    V velocity{};
    KilnVec3 position{10, 50, 10};
};
std::map<KilnEntity, Creature> g_creatures;
bool g_rock_exists = true;
std::map<std::string, int64_t> g_constants;
std::string g_missing;  // a feature this build doesn't have

const void* KILN_CALL component(KilnEntity e, uint32_t hash, uint32_t* size) {
    const auto it = g_creatures.find(e);
    if (it == g_creatures.end()) return nullptr;
    const auto answer = [&](const void* p, size_t n) { return size ? (*size = static_cast<uint32_t>(n), p) : p; };
    if (hash == 1) return answer(it->second.actor.data(), it->second.actor.size());
    if (hash == 2) return answer(&it->second.velocity, sizeof(V));
    if (hash == 3) return answer(it->second.collider.data(), it->second.collider.size());
    return nullptr;
}

kiln_rules_test::GfHost g_gf;
gf::ScopedFake g_fake_entity, g_fake_step;
KilnApi g_core{};
KilnWorldApi g_world{};
uint64_t g_step = 100;

struct Build {
    bool body_layout = true, contact_layout = true, held = false;
    std::string missing_feature, missing_constant, missing_symbol;
};
void setup(const Build& build = {}) {
    contact_reset_for_test();
    g_fake_entity.reset();
    g_fake_step.reset();
    g_gf.custom_resolve = [build](std::string_view name, uintptr_t* out) {
        if (name == build.missing_symbol) return false;
        if (name == "rules/ResolveActorCollider") *out = reinterpret_cast<uintptr_t>(&game_step);
        else if (name == "world/CurrentEntityId") *out = 0x2000;
        else if (name == "world/RiderContactId") *out = 0x3000;
        else if (name == "world/RiderContactSweep") *out = 0x4000;
        else if (name == "world/RiderContactPush") *out = 0x5000;
        else if (name == "creature-flight/BodySweep") *out = 0x6000;
        else return false;
        return true;
    };
    g_gf.installs = 0;
    g_gf.rebuild();
    g_fake_entity = gf::world::currentEntityId::set_fake(&entity_id);
    g_fake_step = gf::rules::resolveActorCollider::set_fake(&game_step);
    g_missing = build.missing_feature;
    g_constants = {
        {"creature-flight/sweep.capsule", 0x40}, {"creature-flight/sweep.poses", 0x140}, {"creature-flight/capsule.offset", 8},
        {"creature-flight/capsule.rotation", 0x14}, {"creature-flight/capsule.radius", 0x50},
        {"creature-flight/capsule.length", 0x54}, {"creature-flight/pose.rotation", 0x10}, {"creature-flight/pose.bytes", 0x20},
        {"creature-flight/shape.width", 0x10}, {"creature-flight/shape.height", 0x14}, {"creature-flight/shape.bytes", 40},
        {"world/riderContact.hits", 0x1c48}, {"queries/hit.stride", 104}, {"queries/hit.entity", 4},
        {"creature-flight/hit.fraction", 0x4c}, {"creature-flight/hit.fraction_set", 0x50},
        {"creature-flight/hit.normal", 0x18}, {"creature-flight/hit.position", 0xc}, {"creature-flight/hit.voxel", 0x64},
        {"creature-flight/hit.voxel_set", 0x65},
    };
    g_constants.erase(build.missing_constant);
    g_core.feature = [](KilnStr name) { return std::string_view(name.ptr, name.len) != g_missing; };
    g_core.constant = [](KilnStr name, int64_t* out) {
        const auto it = g_constants.find(std::string(name.ptr, name.len));
        if (it == g_constants.end()) return KilnResult{KILN_ERR_NOT_FOUND};
        *out = it->second;
        return KilnResult{KILN_OK};
    };
    g_api = &g_core;
    g_world.component_hash = [](KilnStr name) -> uint32_t {
        const std::string_view n(name.ptr, name.len);
        return n == "Actor" ? 1 : n == "Velocity" ? 2 : n == "MovementCollider" ? 3 : 0;
    };
    g_world.component = &component;
    g_world.exists = [](KilnEntity e) { return (e == kRock && g_rock_exists) || g_creatures.contains(e); };
    g_world.position = [](KilnEntity e, KilnVec3* out) {
        const auto it = g_creatures.find(e);
        if (it == g_creatures.end()) return KilnResult{KILN_ERR_NOT_FOUND};
        *out = it->second.position;
        return KilnResult{KILN_OK};
    };
    contact_init(&g_world, build.body_layout, build.contact_layout, build.held);
    g_creatures.clear();
    g_creatures[kHorse], g_creatures[kOther];
    g_found.clear();
    g_casts.clear();
    g_passes = 1;
    g_jump_shape = false;
    g_frame_noise = 0;
    g_way = {0, 0, 0.5f};
    g_rock_exists = true;
    g_logged = g_lookups = 0;
    contact_pre(1, ++g_step);
}

void actor(KilnEntity e, uint64_t flags) { std::memcpy(g_creatures[e].actor.data() + g_layout.actor_state, &flags, sizeof flags); }

struct Result {
    bool set = true, hit = false, ground = false;
    V hit_normal{}, ground_normal{0, 1, 0};
    float distance = 0;
    KilnEntity ground_entity = 0;
    uint8_t ground_voxel = 0;
};
void result(const Result& r, KilnEntity e = kHorse) {
    auto& c = g_creatures[e].collider;
    c.fill(0);
    const auto put = [&](uint32_t at, const auto& value) { std::memcpy(c.data() + at, &value, sizeof value); };
    c[g_layout.collider_enabled] = 1, c[g_layout.collider_result_set] = r.set;
    put(g_layout.hit_normal, r.hit_normal), put(g_layout.ground_normal, r.ground_normal);
    put(g_layout.collider_ground_distance, r.distance), put(g_layout.ground_entity, r.ground_entity);
    c[g_layout.ground_voxel] = r.ground_voxel, c[g_layout.has_ground] = r.ground, c[g_layout.has_hit] = r.hit;
}

const KilnFlightBody kBody{{0, 1.5f, 0}, {0, 2.5f, 0}, 0.5f, 0};  // War Horse's: 1.0 to 3.0 over the hooves

// The Pre of the next step, with one followed creature.
void pre(const KilnFlightBody* body, Q rotation = {}, bool read = false, V velocity = {0, 0, 30}, KilnEntity e = kHorse) {
    contact_pre(1, ++g_step);
    InTheAir creature;
    creature.entity = e;
    creature.body = body;
    creature.read = read;
    std::memcpy(creature.rotation, &rotation, sizeof rotation);
    creature.velocity = {velocity.x, velocity.y, velocity.z};
    contact_follow(creature);
    contact_commit(reinterpret_cast<uintptr_t>(g_server));
}

void move(KilnEntity e = kHorse, const Job& job = g_server_job) {
    Ctx ctx{&job, e};
    void* slots[4]{g_creatures[e].actor.data(), nullptr, nullptr, nullptr};
    int iter = 0, frame = 0, platform = 0, a7 = 0, a8 = 0, a9 = 0;
    g_casts.clear();
    g_seen_config = nullptr;
    if (!gf::rules::resolveActorCollider::invoke_for_test(&ctx, &iter, &frame, &platform, g_row, slots, &a7, &a8, &a9).ok())
        game_step(&ctx, &iter, &frame, &platform, g_row, slots, &a7, &a8, &a9);  // a build without the step's address
}

// The template's own shape: a flat cylinder, with its own centres.
bool stock() {
    if (g_seen_config != &g_template || g_casts.size() != 2) return false;
    return !g_casts[0].capsule && !g_casts[1].capsule && close(g_casts[0].centre, V{0, 0.97f, 0}, 0.01f);
}

// Every cast of the step is this capsule, turned with the creature about its origin.
bool capsule(const KilnFlightBody& body, Q rotation, size_t casts = 2) {
    if (g_casts.size() != casts) return false;
    V a{body.from[0], body.from[1], body.from[2]}, b{body.to[0], body.to[1], body.to[2]};
    a = turn(rotation, a), b = turn(rotation, b);
    V at = g_from;
    for (size_t i = 0; i < casts; ++i) {
        if (i % 2 == 0) at = add(at, g_way);
        const Cast& c = g_casts[i];
        const bool straight = close(c.foot, add(at, a)) && close(c.top, add(at, b));
        const bool swapped = close(c.foot, add(at, b)) && close(c.top, add(at, a));
        if (!c.capsule || std::abs(c.radius - body.radius) > 1e-5f || !(straight || swapped)) return false;
        if (!close(c.centre, V{(a.x + b.x) / 2, (a.y + b.y) / 2, (a.z + b.z) / 2})) return false;
        if (c.mask != (i % 2 ? 6u : 1u)) return false;
    }
    return true;
}

// ---- the body ----

void the_body_turns_with_the_creature() {
    setup();
    actor(kHorse, kFlying);
    CHECK(flight_body_state(nullptr) == KILN_CAP_REASON_NONE);
    const Q rotations[] = {{}, about('y', 130), about('x', 45), about('x', -80), about('z', 60), about('x', 180),
                           mul(mul(about('y', -70), about('x', 50)), about('z', 35))};
    const KilnFlightBody bodies[] = {
        kBody,
        {{0, 1.5f, -0.6f}, {0, 1.5f, 0.6f}, 0.45f, 0},       // a trunk that lies along the creature
        {{0.2f, 2.5f, 0.3f}, {-0.1f, 0.9f, -0.4f}, 0.3f, 0},  // given from the top down
        {{-0.7f, 1, 0}, {0.7f, 1, 0}, 0.2f, 0},              // across
        {{0, 0.1f, 0}, {0, -1, 0}, 0.6f, 0},                 // below the feet: Kiln has no opinion
        {{0, 1, 0}, {0, 9, 0}, 4, 0},
    };
    for (const auto& body : bodies)
        for (const auto& q : rotations) {
            pre(&body, q);
            move();
            CHECK(capsule(body, q));
        }
    CHECK(g_aligned && flight_body_state(nullptr) == KILN_CAP_REASON_NONE && !g_logged);
    g_passes = 4;
    pre(&kBody, rotations[6]);
    move();
    CHECK(capsule(kBody, rotations[6], 8));
    g_passes = 1;

    // A ball: the ends in one place.
    const KilnFlightBody ball{{0, 2, 0.4f}, {0, 2, 0.4f}, 1, 0};
    pre(&ball, about('x', 30));
    move();
    CHECK(g_casts.size() == 2 && g_casts[0].capsule && close(g_casts[0].centre, turn(about('x', 30), V{0, 2, 0.4f})));
    CHECK(close(g_casts[0].foot, g_casts[0].top, 0.051f) && g_casts[0].radius == 1);
}

void the_body_counts_in_the_air_only() {
    setup();
    for (const uint64_t flags : {kGrounded, uint64_t{0}, ~kFlying}) {
        actor(kHorse, flags);
        pre(&kBody);
        move();
        CHECK(stock());
    }
    actor(kHorse, kFlying);
    move();  // the step in which the engine took it off, after the same Pre
    CHECK(capsule(kBody, {}));
    actor(kHorse, kGrounded);
    move();
    CHECK(stock());

    // Another creature, another world with the same ids, and a flight without a body keep the template's shape.
    actor(kHorse, kFlying);
    actor(kOther, kFlying);
    pre(&kBody);
    move(kOther);
    CHECK(stock());
    move(kHorse, g_client_job);
    CHECK(stock());
    move();
    CHECK(capsule(kBody, {}));
    pre(nullptr, {}, true);
    move();
    CHECK(stock());
    // Nobody is followed any more: no entity id is asked for.
    contact_pre(1, ++g_step);
    contact_commit(reinterpret_cast<uintptr_t>(g_server));
    g_lookups = 0;
    move();
    CHECK(stock() && g_lookups == 0);
    // No rotation to be read, or one that is none.
    pre(&kBody, Q{0, 0, 0, 0});
    move();
    CHECK(stock());

    // The small shape around the feet, which the step casts in a jump, stays; the others are the body.
    // A wide body makes it a flat cylinder, a thin one a capsule.
    KilnFlightBody thin = kBody;
    thin.radius = 0.2f;
    for (const auto& body : {kBody, thin}) {
        pre(&body);
        g_jump_shape = true;
        move();
        CHECK(g_casts.size() == 3 && g_casts[0].capsule == (body.radius < 0.3f) && close(g_casts[0].centre, V{0, 0.6f, 0}));
        if (g_casts[0].capsule) CHECK(std::abs(g_casts[0].height - 0.6f) < 1e-3f && std::abs(g_casts[0].radius - body.radius) < 1e-3f);
        g_casts.erase(g_casts.begin());
        CHECK(capsule(body, {}));
        g_jump_shape = false;
        pre(&body);
        CHECK(flight_body_state(nullptr) == KILN_CAP_REASON_NONE && g_logged == 0);
    }
}

void a_config_another_hook_gives_stays_the_steps() {
    setup();
    actor(kHorse, kFlying);
    static Config scaled{3, 4, 0.5f, 0.5f};
    static const void* scaled_row[2]{g_row[0], &scaled};
    std::memcpy(scaled.rest, g_template.rest, sizeof scaled.rest);
    const auto resize = gf::rules::resolveActorCollider::before(
        8, [](gf::rules::resolveActorCollider::BeforeEvent& event) { event.arg5 = scaled_row; });
    CHECK(static_cast<bool>(resize));
    pre(&kBody);
    move();
    CHECK(capsule(kBody, {}));  // a flight's body isn't scaled
    actor(kHorse, kGrounded);
    move();
    CHECK(g_seen_config == &scaled);
}

void an_odd_cast_stays_the_games() {
    setup();
    actor(kHorse, kFlying);
    g_frame_noise = 0.1f;
    pre(&kBody);
    move();
    CHECK(g_casts.size() == 2 && close(g_casts[0].centre, V{0, 2 - 0.005f, 0}, 1e-3f));  // nothing written
    g_frame_noise = 0;
    move();
    CHECK(capsule(kBody, {}));  // the next one has the body again
    pre(&kBody);
    CHECK(flight_body_state(nullptr) == KILN_CAP_REASON_NONE && g_logged == 1);
    CHECK(g_log.find("radius is 0.6000, expected 0.5000") != std::string::npos);  // the config's margin: 1.0 wide
    // However many there are, as long as others are right.
    for (int i = 0; i < 200; ++i) {
        g_frame_noise = i % 2 ? 0 : 0.1f;
        pre(&kBody);
        move();
    }
    pre(&kBody);
    CHECK(flight_body_state(nullptr) == KILN_CAP_REASON_NONE && g_logged == 1);
}

void another_sweep_turns_the_body_off() {
    setup();
    actor(kHorse, kFlying);
    g_frame_noise = 0.1f;
    std::string why;
    int steps = 0;
    for (; steps < 1000; ++steps) {
        pre(&kBody);
        if (flight_body_state(&why) != KILN_CAP_REASON_NONE) break;
        move();
        CHECK(close(g_casts[0].centre, V{0, 2 - 0.005f, 0}, 1e-3f));
    }
    CHECK(steps == 64);  // two casts a step
    CHECK(flight_body_state(&why) == KILN_CAP_REASON_FAULTED && !why.empty() && g_logged == 2);
    g_frame_noise = 0;
    move();
    CHECK(stock());
    pre(&kBody);
    CHECK(g_logged == 2);
}

void builds_without_the_places() {
    Build builds[7];
    builds[0].missing_feature = "creature_flight.body_sweep";
    builds[1].missing_constant = "creature-flight/sweep.poses";
    builds[2].body_layout = false;
    builds[3].held = true;
    builds[4].missing_symbol = "creature-flight/BodySweep";
    builds[5].missing_symbol = "rules/ResolveActorCollider";
    for (int i = 0; i < 6; ++i) {
        setup(builds[i]);
        actor(kHorse, kFlying);
        pre(&kBody);
        if (i < 4) {
            CHECK(flight_body_state(nullptr) == (i == 3 ? KILN_CAP_REASON_POLICY : KILN_CAP_REASON_SYMBOL_MISSING));
            CHECK(g_gf.installs == 0);
        }
        pre(&kBody);
        if (i >= 4) CHECK(flight_body_state(nullptr) == KILN_CAP_REASON_FAULTED);
        move();
        CHECK(stock());
        // What it hit is still told, without its kind.
        actor(kHorse, kFlying);
        pre(nullptr, {}, true, {0, 0, 30});
        move();
        result({.hit = true, .hit_normal = {0, 0, -2}});
        contact_pre(1, ++g_step);
        KilnFlightContact c{};
        CHECK(contact_take(kHorse, &c) && c.kind == KILN_FLIGHT_CONTACT_UNKNOWN && close(c.normal, V{0, 0, -1}));
    }
}

void a_body_kiln_takes() {
    CHECK(valid_flight_body(kBody));
    const auto with = [](auto change) {
        KilnFlightBody b = kBody;
        change(b);
        return valid_flight_body(b);
    };
    CHECK(with([](auto& b) { b.radius = 0.05f; }) && with([](auto& b) { b.radius = 8; }));
    CHECK(with([](auto& b) { b.from[1] = -16, b.to[2] = 16; }));
    // Values beyond the tested ±16 m ends and 0.05..8 m radius are allowed (W17).
    CHECK(with([](auto& b) { b.radius = 0.049f; }) && with([](auto& b) { b.radius = 8.1f; }));
    CHECK(with([](auto& b) { b.from[1] = 16.1f; }) && with([](auto& b) { b.to[2] = -16.1f; }));
    for (const float bad : {0.0f, -1.0f, NAN, INFINITY})
        CHECK(!with([bad](auto& b) { b.radius = bad; }));
    for (const float bad : {NAN, INFINITY, -INFINITY})
        for (int i = 0; i < 3; ++i) CHECK(!with([=](auto& b) { b.from[i] = bad; }) && !with([=](auto& b) { b.to[i] = bad; }));
    CHECK(!with([](auto& b) { b.reserved = 1; }));
}

// ---- what it hit ----

KilnFlightContact g_contact;
// One step at `velocity` in which the game's casts find `found`, and what the next Pre says about it.
bool hits(std::vector<std::vector<GameHit>> found, V velocity = {0, 0, 30}, Result r = {.hit = true, .hit_normal = {0, 0.6f, -0.8f}},
          const KilnFlightBody* body = nullptr, V after = {1, 2, 3}) {
    actor(kHorse, kFlying);
    g_creatures[kHorse].velocity = velocity;
    g_passes = std::max<int>(1, static_cast<int>(found.size() + 1) / 2);
    pre(body, {}, true, velocity);
    g_found = std::move(found);
    move();
    g_found.clear();
    result(r);
    g_creatures[kHorse].velocity = after;
    contact_pre(1, ++g_step);
    g_contact = {};
    return contact_take(kHorse, &g_contact);
}

void what_it_hit() {
    setup();
    actor(kHorse, kFlying);
    const V back{0, 0, -1}, at{10, 51, 10.4f};
    CHECK(hits({{{0, back, at, 0.5f, 40}}}));
    CHECK(g_contact.kind == KILN_FLIGHT_CONTACT_TERRAIN && g_contact.entity == 0 && g_contact.step == g_step - 1);
    CHECK(close(g_contact.normal, back) && close(g_contact.before, V{0, 0, 30}) && close(g_contact.after, V{1, 2, 3}));
    CHECK(g_contact.flags == KILN_FLIGHT_CONTACT_POSITION && std::abs(g_contact.position.z - 10.4) < 1e-4 &&
          std::abs(g_contact.position.y - 51) < 1e-4);
    KilnFlightContact again{};
    contact_pre(1, ++g_step);
    CHECK(!contact_take(kHorse, &again));  // of one step only

    const auto kind = [&](KilnEntity e, int voxel) {
        CHECK(hits({{{e, back, at, 0.5f, voxel}}}));
        return std::pair{g_contact.kind, g_contact.entity};
    };
    using K = std::pair<uint32_t, KilnEntity>;
    CHECK(kind(0, 1) == K(KILN_FLIGHT_CONTACT_TERRAIN, 0) && kind(0, 127) == K(KILN_FLIGHT_CONTACT_TERRAIN, 0));
    CHECK(kind(0, 128) == K(KILN_FLIGHT_CONTACT_BUILDING, 0) && kind(0, 255) == K(KILN_FLIGHT_CONTACT_BUILDING, 0));
    CHECK(kind(0, -1) == K(KILN_FLIGHT_CONTACT_UNKNOWN, 0) && kind(0, 0) == K(KILN_FLIGHT_CONTACT_UNKNOWN, 0));
    CHECK(kind(kPlayer, -1) == K(KILN_FLIGHT_CONTACT_PLAYER, kPlayer) && kind(1023, -1) == K(KILN_FLIGHT_CONTACT_PLAYER, 1023));
    CHECK(kind(kOther, -1) == K(KILN_FLIGHT_CONTACT_CREATURE, kOther));
    CHECK(kind(kRock, -1) == K(KILN_FLIGHT_CONTACT_PROP, kRock));
    g_rock_exists = false;
    CHECK(kind(kRock, -1) == K(KILN_FLIGHT_CONTACT_UNKNOWN, 0));
    g_rock_exists = true;
}

void which_hit_counts() {
    setup();
    actor(kHorse, kFlying);
    const V back{0, 0, -1}, up{0, 1, 0}, at{10, 51, 10.4f};
    // The nearest of a pass, whichever of its two casts found it, and never a surface it moves away from.
    CHECK(hits({{{0, back, at, 0.7f, 200}, {0, back, at, 0.4f, 40}}, {{kRock, back, at, 0.3f}, {kOther, {0, 0, 1}, {10, 51, 9}, 0.1f}}}));
    CHECK(g_contact.entity == kRock);
    CHECK(hits({{{0, back, at, 0.2f, 40}}, {{kRock, back, at, 0.3f}}}));
    CHECK(g_contact.kind == KILN_FLIGHT_CONTACT_TERRAIN);
    // Two at once: the harder one.
    CHECK(hits({{{0, up, {10, 50, 10}, 0.2f, 40}, {0, back, at, 0.2f, 200}}}, {0, -5, 30}));
    CHECK(g_contact.kind == KILN_FLIGHT_CONTACT_BUILDING);
    // Over the slide passes of a step the hardest: first a floor, then the wall the slide led to.
    CHECK(hits({{{0, up, {10, 50, 10}, 0.2f, 40}}, {}, {{0, back, {10, 51, 11}, 0.1f, 200}}, {}}, {0, -5, 30}));
    CHECK(g_contact.kind == KILN_FLIGHT_CONTACT_BUILDING && close(g_contact.normal, back));
    CHECK(hits({{{0, back, at, 0.2f, 200}}, {}, {{0, up, {10, 50, 10.5f}, 0.1f, 40}}, {}}, {0, -5, 30}));
    CHECK(g_contact.kind == KILN_FLIGHT_CONTACT_BUILDING);
    // The game leaves a surface behind the shape's middle out, and so does Kiln: here the point lies ahead of it.
    CHECK(hits({{{kRock, back, {10, 51, 9}, 0.0f}, {0, back, at, 0.5f, 40}}}));
    CHECK(g_contact.kind == KILN_FLIGHT_CONTACT_TERRAIN);
    // With a body of its own the middle is the body's.
    CHECK(hits({{{0, {0, -1, 0}, {10, 53, 10}, 0.0f, 40}}}, {0, 20, 0}, {.hit = true, .hit_normal = {0, -1, 0}}, &kBody));
    CHECK(g_contact.kind == KILN_FLIGHT_CONTACT_TERRAIN && g_contact.normal[1] == -1);
    const std::vector<std::vector<GameHit>> between{{{0, {0, -1, 0}, {10, 51.5f, 10}, 0.0f, 40}}};  // the two middles
    CHECK(hits(between, {0, 20, 0}, {.hit = true, .hit_normal = {0, -1, 0}}));
    CHECK(g_contact.kind == KILN_FLIGHT_CONTACT_TERRAIN);
    CHECK(hits(between, {0, 20, 0}, {.hit = true, .hit_normal = {0, -1, 0}}, &kBody));
    CHECK(g_contact.kind == KILN_FLIGHT_CONTACT_UNKNOWN);
    // A jump's cast is no hit of the body: not a rock at the shins, which the game passed over, before the wall behind it.
    g_jump_shape = true;
    for (const KilnFlightBody* body : {static_cast<const KilnFlightBody*>(nullptr), &kBody}) {
        CHECK(hits({{{kRock, back, {10, 50.5f, 10.4f}, 0.1f}}, {{0, {0, 0.6f, -0.8f}, at, 0.5f, 40}}}, {0, 0, 30}, {.hit = true, .hit_normal = {0, 0.6f, -0.8f}}, body));
        CHECK(g_contact.kind == KILN_FLIGHT_CONTACT_TERRAIN && close(g_contact.normal, V{0, 0.6f, -0.8f}));
        // Onto a ledge: the game says it with the normal alone.
        CHECK(hits({{{kRock, back, {10, 50.5f, 10.4f}, 0.1f}}}, {0, -5, 30}, {.hit = true, .hit_normal = {0, 1, 0}}, body));
        CHECK(g_contact.kind == KILN_FLIGHT_CONTACT_UNKNOWN && close(g_contact.normal, V{0, 1, 0}) && g_contact.flags == 0);
    }
    g_jump_shape = false;
    // The casts found nothing Kiln could read: the game's own normal, and no guess at a kind or a place.
    CHECK(hits({}));
    CHECK(g_contact.kind == KILN_FLIGHT_CONTACT_UNKNOWN && close(g_contact.normal, V{0, 0.6f, -0.8f}) && g_contact.flags == 0);
}

void the_game_says_whether_it_hit() {
    setup();
    actor(kHorse, kFlying);
    const V back{0, 0, -1}, at{10, 51, 10.4f};
    const std::vector<std::vector<GameHit>> wall{{{0, back, at, 0.5f, 40}}};
    CHECK(!hits(wall, {0, 0, 30}, {}));  // a graze: found, but the movement went on as it was
    CHECK(!hits(wall, {0, 0, 30}, {.set = false, .hit = true, .hit_normal = back}));
    CHECK(!hits({}, {0, 0, 30}, {.hit = true}));  // no direction at all

    // The ray below the feet: into the ground, resting on it, over it.
    const Result floor{.ground = true, .ground_normal = {0, 1, 0}, .ground_voxel = 130};
    CHECK(hits({}, {3, -8, 0}, floor));
    CHECK(g_contact.kind == KILN_FLIGHT_CONTACT_BUILDING && close(g_contact.normal, V{0, 1, 0}) &&
          g_contact.flags == KILN_FLIGHT_CONTACT_POSITION && g_contact.position.y == 50);
    CHECK(!hits({}, {3, 0, 0}, floor));
    Result above = floor;
    above.distance = 0.01f;
    CHECK(!hits({}, {3, -8, 0}, above));
    Result on_rock = floor;
    on_rock.ground_voxel = 0, on_rock.ground_entity = kRock;
    CHECK(hits({}, {3, -8, 0}, on_rock));
    CHECK(g_contact.kind == KILN_FLIGHT_CONTACT_PROP && g_contact.entity == kRock);
    // Both in one step: the harder one.
    Result both = floor;
    both.hit = true;
    CHECK(hits(wall, {0, -8, 30}, both) && g_contact.kind == KILN_FLIGHT_CONTACT_TERRAIN);
    CHECK(hits(wall, {0, -20, 5}, both) && g_contact.kind == KILN_FLIGHT_CONTACT_BUILDING);
}

void before_is_what_moved_it() {
    setup();
    actor(kHorse, kFlying);
    pre(nullptr, {}, true, {0, 0, 1});
    contact_moves(kHorse, {0, 0, 40});  // Kiln's order went into the engine's store
    contact_moves(kOther, {9, 9, 9});
    move();
    result({.hit = true, .hit_normal = {0, 0, -1}});
    contact_pre(1, ++g_step);
    KilnFlightContact c{};
    CHECK(contact_take(kHorse, &c) && close(c.before, V{0, 0, 40}));
}

void costs_nothing_unread() {
    setup();
    actor(kHorse, kFlying);
    contact_moves(kHorse, {1, 1, 1});
    pre(nullptr);  // a flight without a body that nobody reads
    move();
    CHECK(g_gf.installs == 0 && g_lookups == 0);
    result({.hit = true, .hit_normal = {0, 0, -1}});
    contact_pre(1, ++g_step);
    KilnFlightContact c{};
    CHECK(!contact_take(kHorse, &c));
    pre(&kBody);  // a body, nobody reads: the step's entry, its return and the shape's place
    const int with_body = g_gf.installs;
    CHECK(with_body > 0);
    pre(&kBody);
    CHECK(g_gf.installs == with_body);
    pre(&kBody, {}, true);
    CHECK(g_gf.installs == with_body + 1);  // the hits' place
    pre(&kBody, {}, true);
    CHECK(g_gf.installs == with_body + 1);
    // Another world: what was found is of the old one.
    move();
    contact_pre(2, 1);
    CHECK(!contact_take(kHorse, &c));
}

}  // namespace

int main() {
    the_body_turns_with_the_creature();
    the_body_counts_in_the_air_only();
    a_config_another_hook_gives_stays_the_steps();
    an_odd_cast_stays_the_games();
    another_sweep_turns_the_body_off();
    builds_without_the_places();
    a_body_kiln_takes();
    what_it_hit();
    which_hit_counts();
    the_game_says_whether_it_hit();
    before_is_what_moved_it();
    costs_nothing_unread();
    contact_reset_for_test();
    g_fake_entity.reset();
    g_fake_step.reset();
    std::printf("flight-contact-test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
