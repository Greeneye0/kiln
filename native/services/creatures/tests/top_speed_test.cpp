// SPDX-License-Identifier: MIT
// A top speed kept in a jump (top_speed.cpp) in a small world that does the game's steps in the game's order: the tick
// looks at what the step before left, the game's mover writes Velocity, Kiln's stage right after it, then the next step.
#include <array>
#include <cmath>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <string>
#include <string_view>
#include <vector>

#include "../internal.h"

#define CHECK(x) \
    do { \
        if (!(x)) { \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #x); \
            std::exit(1); \
        } \
    } while (0)

namespace {
constexpr int32_t kMover = 12;
constexpr uint64_t kGrounded = 1ull << 0, kJumping = 1ull << 1, kDead = 1ull << 7, kFalling = 1ull << 32,
                   kFlying = 1ull << 39, kSwimming = 1ull << 43;

struct Body {
    std::array<uint8_t, 16> actor{};
    std::array<uint8_t, 24> velocity{};  // the game keeps the three numbers somewhere in the component
    float cap = -1;                      // the top speed layers.cpp reports; < 0: none
    bool marked = false;
};

struct Wrap {
    int32_t program, stage;
    KilnWrapStageFn fn;
    void* user;
    KilnHandle handle;
    bool active;
};

struct World {
    KilnWorldApi api{};
    std::map<KilnEntity, Body> bodies;
    std::vector<Wrap> wraps;
    KilnHandle next = 100;
    bool has_mover = true, writes_velocity = true, has_type = true;
    std::string_view no_flag;  // a state flag this game doesn't have
    uint32_t disabled = 0;
    int finds = 0, warnings = 0, components = 0;
} *g = nullptr;

constexpr uintptr_t kStateFlags = 0x51;  // the enum's record in the fake reflection
constexpr uint32_t kVelocityAt = 12;  // where the fake reflection puts velocity.x

void flags(Body& b, uint64_t v) { std::memcpy(b.actor.data() + 8, &v, 8); }
void velocity(Body& b, float x, float y, float z) {
    const float v[3] = {x, y, z};
    std::memcpy(b.velocity.data() + kVelocityAt, v, sizeof v);
}
std::array<float, 3> velocity(const Body& b) {
    std::array<float, 3> v{};
    std::memcpy(v.data(), b.velocity.data() + kVelocityAt, sizeof v);
    return v;
}
bool near(float a, float b) { return std::abs(a - b) < 0.02f; }
}  // namespace

namespace kcr {
KilnOwner g_owner = 7;
Layout L;
void logf(int level, const char*, ...) { if (g) g->warnings += level == KILN_LOG_WARN; }

void* component(KilnEntity e, uint32_t hash, uint32_t* size) {
    ++g->components;
    if (size) *size = 0;
    const auto it = g->bodies.find(e);
    if (it == g->bodies.end()) return nullptr;
    if (hash == ecs_hash("Actor")) {
        if (size) *size = sizeof it->second.actor;
        return it->second.actor.data();
    }
    if (hash == ecs_hash("Velocity")) {
        if (size) *size = sizeof it->second.velocity;
        return it->second.velocity.data();
    }
    return nullptr;
}
bool seh_read(const void* p, void* out, size_t n) { std::memcpy(out, p, n); return true; }
bool type_info(std::string_view qname, TypeInfo* out, std::string*) {
    if (qname == "keen::ecs::Velocity" ? !g->has_type : qname != "keen::ecs::Actor") return false;
    out->qname = std::string(qname);
    return true;
}
bool resolve_path(const TypeInfo& type, std::string_view path, FieldRef* out, std::string*) {
    if (type.qname == "keen::ecs::Actor") {
        if (path != "currentState") return false;
        out->offset = 8, out->bytes = 8, out->enum_type = kStateFlags;
        return true;
    }
    if (path != "velocity.x") return false;
    out->offset = kVelocityAt, out->bytes = 4, out->kind = VKind::Float;
    return true;
}
bool enum_value(uintptr_t enum_type, std::string_view name, int64_t* out) {
    CHECK(enum_type == kStateFlags);
    static const std::map<std::string_view, int64_t> flags{
        {"Grounded", 0},        {"Jumping", 1},         {"Dead", 7},    {"Climbing", 34},        {"Attached", 36},
        {"HangGliding", 37},    {"AttachedToHook", 38}, {"Flying", 39}, {"FloatingOnWater", 43}, {"UnderWater", 44}};
    const auto it = flags.find(name);
    if (it == flags.end() || name == g->no_flag) return false;
    *out = it->second;
    return true;
}
void layers_top_speeds(std::vector<TopSpeed>* out) {
    for (const auto& [id, b] : g->bodies)
        if (b.cap >= 0) out->push_back({id, b.cap});
}
}  // namespace kcr

namespace {
int32_t KILN_CALL find(uint32_t kind, KilnStr name) {
    CHECK(kind == KILN_WORLD_SERVER);
    ++g->finds;
    return g->has_mover && std::string_view(name.ptr, name.len) == "locomotion_execution" ? kMover : -1;
}
int32_t KILN_CALL list(uint32_t, int32_t index, int32_t which, KilnStr* names, uint32_t capacity) {
    CHECK(index == kMover);
    std::vector<KilnStr> all;
    if (which == KILN_GAME_LIST_WRITE) {
        all = {{"Actor", 5}, {"DynamicLocomotion", 17}};
        if (g->writes_velocity) all.push_back({"Velocity", 8});
    }
    for (size_t i = 0; i < all.size() && i < capacity; ++i) names[i] = all[i];
    return static_cast<int32_t>(all.size());
}
KilnResult KILN_CALL wrap(KilnOwner owner, uint32_t kind, int32_t index, int32_t stage, int32_t, KilnWrapStageFn fn,
                          void* user, KilnHandle* out) {
    CHECK(owner == kcr::g_owner && kind == KILN_WORLD_SERVER && index == kMover && stage == KILN_WRAP_AFTER && fn);
    g->wraps.push_back({index, stage, fn, user, *out = g->next++, false});
    return KILN_OK;
}
KilnResult KILN_CALL unwrap(KilnHandle handle) {
    CHECK(std::erase_if(g->wraps, [&](const Wrap& w) { return w.handle == handle; }) == 1);
    return KILN_OK;
}
KilnResult KILN_CALL info(KilnHandle handle, KilnGameWrapInfo* out) {
    for (const Wrap& w : g->wraps) {
        if (w.handle != handle) continue;
        out->state = w.active ? KILN_WRAP_ACTIVE : KILN_WRAP_PENDING;
        out->disabled = g->disabled, out->gone = 0, out->detail[0] = 0;
        return KILN_OK;
    }
    return KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL iterate(KilnGameSlice*, KilnSliceEntityFn each, void* user) {
    uint32_t row = 0;
    for (auto& [id, body] : g->bodies) {
        uint64_t iter[2]{id, 0};
        if (each(iter, row++, id, user)) break;
    }
    return KILN_OK;
}
void* KILN_CALL slot(KilnGameSlice*, const uint64_t* iter, int32_t which, int32_t i, uint32_t* size, uint8_t* writable) {
    CHECK(which == KILN_GAME_LIST_WRITE && i == 2);
    Body& b = g->bodies.at(static_cast<KilnEntity>(iter[0]));
    *writable = 1;
    *size = sizeof b.velocity;
    return b.velocity.data();
}
KilnResult KILN_CALL mark(KilnGameSlice*, const uint64_t* iter, int32_t, int32_t) {
    g->bodies.at(static_cast<KilnEntity>(iter[0])).marked = true;
    return KILN_OK;
}

struct Harness : World {
    Harness() {
        g = this;
        api.header = {sizeof api, KILN_WORLD_VERSION};
        api.game_program_find = &::find;
        api.game_program_list = &::list;
        api.game_program_wrap = &::wrap;
        api.game_program_unwrap = &::unwrap;
        api.game_wrap_info = &::info;
        api.game_slice_iterate = &::iterate;
        api.game_slice_slot = &::slot;
        api.game_slice_mark = &::mark;
        kcr::L.actor_state = 8;
        kcr::top_speed_init(&api);
    }
    ~Harness() {
        kcr::top_speed_reset_for_test();
        g = nullptr;
    }
    Body& body(KilnEntity e, float cap) {
        Body& b = bodies[e];
        b.cap = cap;
        flags(b, kGrounded);
        return b;
    }
    // One step: the tick, then the game's mover (what it writes for each body), then Kiln's stage.
    template <class Mover>
    void step(Mover mover) {
        for (Wrap& w : wraps) w.active = true;
        kcr::top_speed_pre();
        for (auto& [id, b] : bodies) b.marked = false;
        mover();
        std::vector<uint32_t> ids;
        for (const auto& [id, b] : bodies) ids.insert(ids.end(), {static_cast<uint32_t>(id), 0});
        KilnGameSlice slice{};
        slice.size = sizeof slice;
        slice.world_kind = KILN_WORLD_SERVER;
        slice.count = static_cast<uint32_t>(bodies.size());
        slice.entity_ids = ids.data();
        slice.entity_stride = 8;
        slice.stage = KILN_WRAP_AFTER;
        for (const Wrap& w : std::vector<Wrap>(wraps))
            if (w.active) w.fn(&slice, w.user);
    }
    void step() {
        step([] {});
    }
};

// Gallop (one step grounded at `speed` along x), then the game's jump: it takes the body down to 5 m/s.
void gallop_and_jump(Harness& h, Body& b, float speed, float game = 5.f) {
    flags(b, kGrounded);
    velocity(b, speed, 0, 0);
    h.step();
    h.step([&] {  // actor_jump starts it inside the step: that one step is the game's own
        flags(b, kJumping);
        velocity(b, game, 3, 0);
    });
    CHECK(near(velocity(b)[0], game));
    h.step([&] { velocity(b, game, 2, 0); });
}

void test_nothing_is_touched_without_a_top_speed() {
    Harness h;
    Body& b = h.body(1, -1);
    velocity(b, 12, 0, 0);
    h.step();
    flags(b, kJumping);
    h.step([&] { velocity(b, 5, 3, 0); });
    CHECK(h.finds == 0 && h.wraps.empty() && h.components == 0 && !b.marked && near(velocity(b)[0], 5));
}

void test_a_jump_keeps_the_speed_it_left_the_ground_with() {
    Harness h;
    Body& b = h.body(1, 15);
    Body& other = h.body(2, -1);
    velocity(other, 12, 0, 0);
    h.step();
    CHECK(h.wraps.size() == 1);
    flags(other, kJumping);
    gallop_and_jump(h, b, 12);
    CHECK(near(velocity(b)[0], 12) && near(velocity(b)[1], 2) && near(velocity(b)[2], 0) && b.marked);
    // it still steers: the game turns the velocity, Kiln only stretches it
    h.step([&] { velocity(b, 0, 1, 5); velocity(other, 5, 0, 0); });
    CHECK(near(velocity(b)[0], 0) && near(velocity(b)[2], 12) && near(velocity(other)[0], 5) && !other.marked);
    // falling on the way down is still the jump
    flags(b, kFalling);
    h.step([&] { velocity(b, 3, -4, 4); });
    CHECK(near(velocity(b)[0], 7.2f) && near(velocity(b)[1], -4) && near(velocity(b)[2], 9.6f));
    // a speed the game gives that is already more is left, up to the top speed
    h.step([&] { velocity(b, 14, -4, 0); });
    CHECK(near(velocity(b)[0], 14) && !b.marked);
    h.step([&] { velocity(b, 20, -4, 0); });
    CHECK(near(velocity(b)[0], 15));
    // on the ground again: the game's
    flags(b, kGrounded);
    h.step([&] { velocity(b, 4, 0, 0); });
    CHECK(near(velocity(b)[0], 4) && !b.marked);
}

void test_a_top_speed_holds_in_the_jump_too() {
    Harness h;
    Body& slow = h.body(1, 3);  // below the game's own jump speed
    gallop_and_jump(h, slow, 3);
    CHECK(near(velocity(slow)[0], 3));
    // lowered while in the air
    Body& b = h.body(2, 12);
    gallop_and_jump(h, b, 12);
    CHECK(near(velocity(b)[0], 12));
    b.cap = 8;
    h.step([&] { velocity(b, 5, 0, 0); });
    CHECK(near(velocity(b)[0], 8));
    // taken back while in the air
    b.cap = -1;
    h.step([&] { velocity(b, 5, 0, 0); });
    CHECK(near(velocity(b)[0], 5) && !b.marked);
}

void test_a_jump_from_standing_and_a_walk_off_a_ledge_are_the_games() {
    Harness h;
    Body& b = h.body(1, 15);
    gallop_and_jump(h, b, 0, 2);
    CHECK(near(velocity(b)[0], 2) && !b.marked);
    flags(b, kGrounded);
    velocity(b, 12, 0, 0);
    h.step();
    flags(b, kFalling);
    h.step([&] { velocity(b, 5, -1, 0); });
    CHECK(near(velocity(b)[0], 5) && !b.marked);
}

void test_stopped_by_a_wall_it_goes_on_the_way_it_left() {
    Harness h;
    Body& b = h.body(1, 15);
    gallop_and_jump(h, b, 12);
    h.step([&] { velocity(b, 0, 1, 0); });
    CHECK(near(velocity(b)[0], 12) && near(velocity(b)[2], 0));
}

void test_a_body_that_flies_swims_or_dies_is_left() {
    Harness h;
    Body& b = h.body(1, 15);
    for (const uint64_t carried : {kFlying, kSwimming, kDead}) {
        gallop_and_jump(h, b, 12);
        CHECK(near(velocity(b)[0], 12));
        flags(b, carried | kJumping);
        h.step([&] { velocity(b, 5, 0, 0); });
        CHECK(near(velocity(b)[0], 5) && !b.marked);
    }
}

void test_a_game_without_the_step_keeps_its_own_jump() {
    {
        Harness h;
        h.has_mover = false;  // no server world yet: asked again, and nothing said
        Body& b = h.body(1, 15);
        gallop_and_jump(h, b, 12);
        CHECK(near(velocity(b)[0], 5) && h.wraps.empty() && h.warnings == 0);
        h.has_mover = true;
        gallop_and_jump(h, b, 12);
        CHECK(near(velocity(b)[0], 12) && h.wraps.size() == 1);
    }
    for (const int which : {0, 1, 2, 3}) {
        Harness h;
        if (which == 0) h.writes_velocity = false;
        if (which == 1) h.has_type = false;
        if (which == 2) kcr::L.actor_state = -1;
        if (which == 3) h.no_flag = "AttachedToHook";
        Body& b = h.body(1, 15);
        for (int i = 0; i < 3; ++i) gallop_and_jump(h, b, 12);
        CHECK(near(velocity(b)[0], 5) && h.wraps.empty() && h.warnings == 1);
    }
    Harness h;
    Body& b = h.body(1, 15);
    gallop_and_jump(h, b, 12);
    h.disabled = KILN_WRAP_FAULT;
    for (int i = 0; i < 3; ++i) h.step();
    CHECK(h.wraps.empty() && h.warnings == 1);
}
}  // namespace

int main() {
    test_nothing_is_touched_without_a_top_speed();
    test_a_jump_keeps_the_speed_it_left_the_ground_with();
    test_a_top_speed_holds_in_the_jump_too();
    test_a_jump_from_standing_and_a_walk_off_a_ledge_are_the_games();
    test_stopped_by_a_wall_it_goes_on_the_way_it_left();
    test_a_body_that_flies_swims_or_dies_is_left();
    test_a_game_without_the_step_keeps_its_own_jump();
    std::printf("top speed: ok\n");
    return 0;
}
