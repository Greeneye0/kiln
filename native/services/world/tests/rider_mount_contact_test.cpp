// SPDX-License-Identifier: MIT
// The rider doesn't hold the mount back: the production hooks and taps over the real dispatcher, with a stand-in for the
// game's movement step that chooses a second id, runs its sweep and reads the hit list the way the game does.
#include <cmath>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <limits>
#include <span>
#include <string>
#include <vector>

#include "../../rules/tests/stubs/fake_gf.h"
#include "game_functions/rules.g.h"
#include "game_functions/world.g.h"

#include "../rider_mount_contact.h"
#include "../rider_pairs.h"

namespace gf = kiln::gate::functions;

namespace {
using SecondTap = gf::world::riderContact::tap_secondEntity;
using HitsTap = gf::world::riderContact::tap_sweepHits;
using PushTap = gf::world::riderContact::tap_pushLookup;

constexpr int kStorage = 0x40, kKind = 0x10, kActorState = 0xbf8, kHitCount = 0x1c48, kHitEntity = 4, kStride = 104;
constexpr int kFound = 0x20;
constexpr int kShapeHeight = 4, kShapeStep = 12;
constexpr float kLow = 1.0f, kHigh = 1.56f;  // seats on the stand-in's shape, whose top is at 1.10 m
constexpr uint64_t kGrounded = 1, kFlying = uint64_t{1} << 39;
constexpr uint32_t kMount = 100, kOther = 101, kRider = 16, kSecondRider = 17, kThirdRider = 18, kStranger = 55;
constexpr uint32_t kWall = 0;

int checks = 0, failures = 0;
void check(bool ok, const char* what) {
    ++checks;
    if (ok) return;
    ++failures;
    std::fprintf(stderr, "FAIL %s\n", what);
}

// A ProgramContext: qword 0 is the job, whose qword 0 is the entity storage.
struct Job {
    uint8_t* storage;
};
struct Ctx {
    const Job* job;
    uint32_t entity;
};

alignas(16) uint8_t g_server[0x100]{}, g_client[0x100]{};
std::atomic<uintptr_t> g_world{0};
const Job g_server_job{g_server + kStorage}, g_client_job{g_client + kStorage};

uint32_t g_sits_on = 0;             // the second id the game itself chose
std::vector<uint32_t> g_found;      // what the shape search finds
uint32_t g_seen_second = 0;         // the second id the step's queries then use
std::vector<uint32_t> g_seen_hits;  // the hits the sweep then walks
bool g_moved_whole = true;          // every kept hit kept its own bytes
uint64_t g_count_override = 0;      // a count the game would never write
bool g_throws = false;
int g_lookups = 0;

// The sweep's frame: the shape search's answer as {data, count, capacity} and the tap after the call.
void sweep() {
    alignas(16) static uint8_t frame[0x1c60];
    static std::vector<uint8_t> list;
    list.assign(kStride * (g_found.size() + 1), 0);
    for (size_t i = 0; i < g_found.size(); ++i) {
        uint8_t* hit = list.data() + i * kStride;
        std::memcpy(hit + kHitEntity, &g_found[i], sizeof g_found[i]);
        hit[0] = static_cast<uint8_t>(i + 1);
        hit[kStride - 1] = static_cast<uint8_t>(i + 1);
    }
    uint8_t* data = list.data();
    uint64_t count = g_count_override ? g_count_override : g_found.size();
    std::memcpy(frame + kHitCount - 8, &data, sizeof data);
    std::memcpy(frame + kHitCount, &count, sizeof count);
    KilnRegisters regs{};
    regs.rbp = reinterpret_cast<uintptr_t>(frame);
    HitsTap::trigger_for_test(regs);
    std::memcpy(&count, frame + kHitCount, sizeof count);
    g_seen_hits.clear();
    g_moved_whole = true;
    if (g_count_override) {
        g_moved_whole = count == g_count_override;
        return;
    }
    for (uint64_t i = 0; i < count; ++i) {
        const uint8_t* hit = data + i * kStride;
        uint32_t entity = 0;
        std::memcpy(&entity, hit + kHitEntity, sizeof entity);
        g_seen_hits.push_back(entity);
        g_moved_whole &= hit[0] == hit[kStride - 1] && hit[0] && g_found[hit[0] - 1] == entity;
    }
}

// The mount's movement config, as the game hands it to the step: {Locomotion*, MovementColliderConfig*}.
struct Shape {
    float unused = 0, height = 1.0f, other = 0, step = 0.85f, rest[4]{};
};
static_assert(sizeof(Shape) == 32 && offsetof(Shape, height) == kShapeHeight && offsetof(Shape, step) == kShapeStep);
Shape g_shape;
const void* g_config[2]{nullptr, &g_shape};
const void* g_row = g_config;  // the step's fifth argument
const void* g_seen_row = nullptr;

void game_step(void*, void*, void*, void*, void* row, void*, void*, void*, void*) {
    g_seen_row = row;
    KilnRegisters regs{};
    regs.rbx = g_sits_on;
    SecondTap::trigger_for_test(regs);
    g_seen_second = static_cast<uint32_t>(regs.rbx);
    sweep();
    if (g_throws) throw 1;
}

gf::CallResult<void*> entity_id(void* ctx, void* out) {
    ++g_lookups;
    *static_cast<uint32_t*>(out) = static_cast<Ctx*>(ctx)->entity;
    return {KILN_OK, out};
}

kiln_rules_test::GfHost g_gf;
gf::ScopedFake g_fake_entity, g_fake_step;
std::vector<std::string> g_warnings;
std::vector<std::string> g_lowered;  // the capability rows named with them
void warn(std::span<const char* const> rows, const char* text) {
    g_warnings.emplace_back(text);
    g_lowered.insert(g_lowered.end(), rows.begin(), rows.end());
}

// A fresh dispatcher in which the named symbols are not found.
void setup(const std::vector<std::string>& missing = {}) {
    kw::mount_contact::disarm();
    g_fake_entity.reset();
    g_fake_step.reset();
    g_warnings.clear();
    g_lowered.clear();
    g_gf.custom_resolve = [missing](std::string_view name, uintptr_t* out) {
        for (const auto& gone : missing)
            if (name == gone) return false;
        if (name == "rules/ResolveActorCollider") *out = reinterpret_cast<uintptr_t>(&game_step);
        else if (name == "world/CurrentEntityId") *out = 0x2000;
        else if (name == "world/RiderContactId") *out = 0x3000;
        else if (name == "world/RiderContactSweep") *out = 0x4000;
        else if (name == "world/RiderContactPush") *out = 0x5000;
        else return false;
        return true;
    };
    g_gf.rebuild();
    g_fake_entity = gf::world::currentEntityId::set_fake(&entity_id);
    g_fake_step = gf::rules::resolveActorCollider::set_fake(&game_step);
}

kw::mount_contact::Config config() {
    return {&g_world, kStorage, kKind, kActorState, kHitCount, kHitEntity, kStride, kFound, kShapeHeight, kShapeStep};
}
void arm() { kw::mount_contact::arm(7, config(), &warn); }

alignas(16) uint8_t g_actor[0x1000]{};
void* g_slots[4]{g_actor, nullptr, nullptr, nullptr};
void actor(uint64_t flags) { std::memcpy(g_actor + kActorState, &flags, sizeof flags); }

// One movement step of `entity` in `job`'s world.
void step(uint32_t entity = kMount, const Job& job = g_server_job) {
    Ctx ctx{&job, entity};
    int iter = 0, frame = 0, platform = 0, a7 = 0, a8 = 0, a9 = 0;
    g_seen_second = 0xffffffff;
    g_seen_hits.clear();
    gf::rules::resolveActorCollider::invoke_for_test(&ctx, &iter, &frame, &platform, const_cast<void*>(g_row), g_slots, &a7,
                                                     &a8, &a9);
}

// The same step through the dispatcher's frame call, which lets the game's own fault through as SEH does.
void faulting_step() {
    Ctx ctx{&g_server_job, kMount};
    int iter = 0, frame = 0, platform = 0, a7 = 0, a8 = 0, a9 = 0;
    uint64_t stack[5] = {reinterpret_cast<uint64_t>(g_row), reinterpret_cast<uint64_t>(g_slots),
                         reinterpret_cast<uint64_t>(&a7), reinterpret_cast<uint64_t>(&a8),
                         reinterpret_cast<uint64_t>(&a9)};
    KilnCallFrame call{};
    call.gpr[0] = reinterpret_cast<uint64_t>(&ctx);
    call.gpr[1] = reinterpret_cast<uint64_t>(&iter);
    call.gpr[2] = reinterpret_cast<uint64_t>(&frame);
    call.gpr[3] = reinterpret_cast<uint64_t>(&platform);
    call.stack = stack;
    g_gf.core->invoke_hook_for_test(gf::rules::resolveActorCollider::kStableId, &call, 0);
}

void sits(std::initializer_list<kw::pairs::Pair> pairs) {
    const std::vector<kw::pairs::Pair> list(pairs);
    kw::pairs::publish(list);
}

// The push rule after its lookup of one creature near a falling player: the finds lie 16 bytes apart with the id first,
// their address on the rule's frame, r13 is this one's offset and r15 the program context of the player's row. True when
// the answer still holds the creature, so the push goes on.
bool pushed(uint32_t player, uint32_t creature, const Job& job = g_server_job, bool gone = false) {
    Ctx ctx{&job, player};
    uint32_t found[3][4]{{kOther}, {creature}, {kRider}};
    alignas(16) uint8_t frame[0x40]{};
    const void* list = found;
    std::memcpy(frame + kFound, &list, sizeof list);
    uint8_t creature_memory = 0;
    KilnRegisters regs{};
    regs.rax = gone ? 0 : reinterpret_cast<uintptr_t>(&creature_memory);
    regs.rbp = reinterpret_cast<uintptr_t>(frame);
    regs.r13 = sizeof found[0];
    regs.r15 = reinterpret_cast<uintptr_t>(&ctx);
    const uint64_t before = regs.rax;
    PushTap::trigger_for_test(regs);
    check(regs.rax == before || regs.rax == 0, "the tap writes no other answer");
    return regs.rax != 0;
}

using Ids = std::vector<uint32_t>;
void untouched(const char* what) {
    check(g_seen_second == g_sits_on && g_seen_hits == g_found && g_moved_whole, what);
}

// Low is less than 0.1 m above the top of the shape this step moves, max(height, step + 0.25). On the ground here.
void low_seats() {
    const auto low = [](float seat) {
        sits({{kRider, kMount, seat}});
        step();
        const bool out = g_seen_second == kRider;
        check(g_seen_hits == (out ? Ids{kWall, kStranger} : g_found) && g_moved_whole, "both halves agree about the seat");
        return out;
    };
    const auto shape = [](float height, float step_height) { g_shape.height = height, g_shape.step = step_height; };
    shape(1.0f, 0.85f);
    check(!low(1.56f), "War Horse: 1.56 over a top of 1.10");
    check(!low(std::numeric_limits<float>::infinity()), "a seat whose height is not known is never low");
    shape(1.0f, 0.5f);
    check(!low(1.0f + 0.1f), "0.1 above the top is high");
    check(low(1.09f), "a little less is low");
    check(low(-0.3f), "so is a seat below the mount's origin");
    shape(2.0f, 0.5f);
    check(low(1.56f), "the saddle in the stock collider");
    shape(1.0f, 1.0f);
    check(low(1.34f), "the step height raises the top");
    check(!low(1.36f), "and only as far as step + 0.25");
    for (const float bad : {0.0f, -1.0f, NAN, INFINITY}) {
        shape(bad, 0.5f);
        check(!low(0.5f), "a height that is none: no seat is low");
    }
    for (const float bad : {-1.0f, NAN, INFINITY}) {
        shape(1.0f, bad);
        check(!low(0.5f), "a step height that is none: no seat is low");
    }
    shape(1.0f, 0.5f);
    g_config[1] = nullptr;
    check(!low(0.5f), "nor without a config");
    g_config[1] = &g_shape;
    g_row = nullptr;
    check(!low(0.5f), "nor without the row it comes in");
    g_row = g_config;

    // Another hook gives the step a config of its own, as kiln.visuals does for a body a mod resized: its shape counts,
    // though that hook came later.
    static Shape scaled;
    static const void* scaled_row[2]{nullptr, &scaled};
    {
        const auto resize = gf::rules::resolveActorCollider::before(
            8, [](gf::rules::resolveActorCollider::BeforeEvent& event) { event.arg5 = scaled_row; });
        check(static_cast<bool>(resize), "the other hook is in");
        scaled.height = 2.0f, scaled.step = 0.5f;
        check(low(1.56f) && g_seen_row == scaled_row, "a body made bigger reaches its rider");
        shape(2.0f, 0.5f);
        scaled.height = 1.0f;
        check(!low(1.56f), "one made smaller no longer does");
    }
    check(low(1.56f) && g_seen_row == g_config, "and with that hook gone the game's own config counts again");
    shape(1.0f, 0.85f);

    // A build that doesn't say where the two numbers lie.
    setup();
    auto no_shape = config();
    no_shape.shape_step = -1;
    kw::mount_contact::arm(7, no_shape, &warn);
    check(!low(0.5f), "unknown layout: no seat is low");
    actor(kFlying);
    check(low(0.5f), "in flight the rider is left out all the same");
    actor(kGrounded);
    setup();
    arm();
}
}  // namespace

int main() {
    g_server[kStorage + kKind] = 0;
    g_client[kStorage + kKind] = 1;
    g_world = reinterpret_cast<uintptr_t>(g_server);
    g_found = {kWall, kRider, kStranger};

    setup();
    arm();
    check(g_warnings.empty(), "with both places found nothing is said");
    const int installs = g_gf.installs.load();
    arm();
    check(g_gf.installs.load() == installs && g_warnings.empty(), "arming again hooks nothing twice");

    actor(kFlying);
    step();
    untouched("nobody sits: the step runs as the game does it");
    check(g_lookups == 0, "and asks for no entity id");

    sits({{kRider, kMount}});
    step();
    check(g_seen_second == kRider, "in flight an empty second id becomes the rider's");
    check(g_seen_hits == Ids{kWall, kStranger} && g_moved_whole, "and the rider's hit is dropped, a wall and a stranger stay");

    g_sits_on = 77;
    step();
    check(g_seen_second == 77, "a second id the game set stays");
    check(g_seen_hits == Ids{kWall, kStranger}, "the rider's hit is still dropped");
    g_sits_on = 0;

    step(kOther);
    untouched("a creature nobody sits on keeps every hit");
    step(kRider);
    untouched("the rider's own step is no mount's");

    // Only while it flies: standing, galloping and jumping stay bit for bit.
    for (const uint64_t flags : {kGrounded, uint64_t{0}, ~kFlying}) {
        actor(flags);
        step();
        untouched("without actor flag 39 nothing changes");
    }
    actor(kFlying | kGrounded);
    step();
    check(g_seen_second == kRider, "from the first step with the flag it is the rider's");
    actor(kGrounded);
    step();
    untouched("and from the first step without it, empty again");
    actor(kFlying);

    // The same ids in another world mean other things.
    step(kMount, g_client_job);
    untouched("a client's world is left alone");
    g_world = 0;
    step();
    untouched("and so is every step without a server world");
    g_world = reinterpret_cast<uintptr_t>(g_server);

    // The pair is gone in the first step without it.
    sits({});
    step();
    untouched("nobody sits any more");

    sits({{kRider, kMount}, {kSecondRider, kMount}, {kThirdRider, kMount}});
    g_found = {kRider, kWall, kSecondRider, kStranger, kThirdRider};
    step();
    check(g_seen_second == kRider, "the second id has room for one rider");
    check(g_seen_hits == Ids{kWall, kStranger} && g_moved_whole, "the hits of all riders are dropped, the others keep their order");
    g_found = {kWall, kStranger};
    step();
    check(g_seen_hits == g_found && g_moved_whole, "a list without riders is as it was");
    g_found = {kRider};
    step();
    check(g_seen_hits.empty(), "a list of riders only becomes empty");
    g_found = {};
    step();
    check(g_seen_hits.empty(), "an empty list stays empty");
    g_found = {kRider, kWall};
    g_count_override = uint64_t{1} << 40;
    step();
    check(g_moved_whole, "a count no list has is left alone");
    g_count_override = 0;

    // A low seat keeps its rider out on the ground and in a jump too. Each rider for itself.
    sits({{kRider, kMount, kHigh}, {kSecondRider, kMount, kLow}, {kThirdRider, kMount}});
    g_found = {kRider, kWall, kSecondRider, kStranger, kThirdRider};
    for (const uint64_t flags : {kGrounded, uint64_t{0}}) {
        actor(flags);
        step();
        check(g_seen_hits == Ids{kRider, kWall, kStranger, kThirdRider} && g_moved_whole,
              "without the flag only the low rider's hit is dropped");
        check(g_seen_second == kSecondRider, "the second id is the low rider's, though a high one comes first");
        g_sits_on = 77;
        step();
        check(g_seen_second == 77, "a set second id stays on the ground too");
        g_sits_on = 0;
    }
    actor(kFlying);
    step();
    check(g_seen_hits == Ids{kWall, kStranger} && g_seen_second == kRider, "in flight the seat's height makes no difference");
    actor(kGrounded);
    sits({{kRider, kMount, kLow}});
    g_found = {kWall, kRider, kStranger};
    step();
    check(g_seen_second == kRider && g_seen_hits == Ids{kWall, kStranger}, "one low rider on the ground");
    low_seats();
    actor(kFlying);

    // Nothing outside this mount's own step: another caller of the sweep on the same thread.
    step();
    g_found = {kRider, kWall};
    sweep();
    check(g_seen_hits == g_found, "after the step the sweep drops nothing");
    g_throws = true;
    bool passed_on = false;
    try {
        faulting_step();
    } catch (int) {
        passed_on = true;
    }
    g_throws = false;
    sweep();
    check(passed_on && g_seen_hits == g_found, "nor after a step that faulted");

    // The push away from a falling player: the rider and their own mount are left out of it, nothing else.
    setup();
    arm();
    sits({});
    g_lookups = 0;
    check(pushed(kRider, kMount), "nobody sits: the push is the game's");
    check(g_lookups == 0, "and no entity id is asked for");
    sits({{kRider, kMount}, {kSecondRider, kOther}});
    check(!pushed(kRider, kMount), "the rider's own mount answers gone: no push");
    check(!pushed(kSecondRider, kOther), "so does the other rider's");
    check(pushed(kRider, kOther), "the same rider goes on pushing another creature");
    check(pushed(kSecondRider, kMount), "a rider of another creature pushes this one");
    check(pushed(kStranger, kMount), "another player who falls onto the mount pushes it");
    check(pushed(kRider, kMount, g_client_job), "the same ids in a client's world are not this pair");
    g_world = 0;
    check(pushed(kRider, kMount), "nor without a server world");
    g_world = reinterpret_cast<uintptr_t>(g_server);
    check(!pushed(kRider, kMount, g_server_job, true), "an answer that is already gone stays gone");
    sits({{kRider, kMount, kHigh}, {kSecondRider, kMount, kLow}, {kThirdRider, kMount}});
    for (const uint32_t rider : {kRider, kSecondRider, kThirdRider})
        check(!pushed(rider, kMount), "every rider of the mount, on a high seat or a low one");
    sits({});
    check(pushed(kRider, kMount), "the pair gone, the push is back");
    sits({{kRider, kMount, kLow}});

    // Each place counts for itself.
    g_found = {kWall, kRider, kStranger};
    setup({"world/RiderContactId"});
    arm();
    step();
    using Rows = std::vector<std::string>;
    check(g_warnings.size() == 1 && g_warnings[0].find("second id") != std::string::npos, "one line says which half is missing");
    check(g_lowered == Rows{"world.rider_mount_ids"}, "and which row doesn't hold");
    check(g_seen_second == 0 && g_seen_hits == Ids{kWall, kStranger}, "without the second id the hits are still dropped");
    arm();
    check(g_warnings.size() == 1, "and it is said once");

    setup({"world/RiderContactSweep"});
    arm();
    step();
    check(g_warnings.size() == 1 && g_warnings[0].find("sweep") != std::string::npos, "one line names the sweep");
    check(g_lowered == Rows{"world.rider_mount_sweep"}, "and its row");
    check(g_seen_second == kRider && g_seen_hits == g_found, "without the sweep the second id still holds the rider");

    setup({"world/RiderContactId", "world/RiderContactSweep"});
    arm();
    g_lookups = 0;
    step();
    check(g_warnings.size() == 2, "both halves of the collision missing: a line for each");
    untouched("and the step runs as the game does it");
    check(g_lookups == 0, "with the step's own hooks taken out again");

    sits({{kRider, kMount}});
    check(!pushed(kRider, kMount), "without the collision's places the push is still stopped");

    setup({"rules/ResolveActorCollider"});
    arm();
    check(g_warnings.size() == 1, "without the step itself there is nothing to hook, said once");
    check(g_lowered == Rows{"world.rider_mount_ids", "world.rider_mount_sweep"}, "for both rows");
    check(!pushed(kRider, kMount), "and the push needs no step");

    setup({"world/RiderContactPush"});
    arm();
    check(g_warnings.size() == 1 && g_warnings[0].find("world.rider_mount_push") != std::string::npos,
          "one line names the push");
    check(g_lowered == Rows{"world.rider_mount_push"}, "and its row");
    check(pushed(kRider, kMount), "without its place the push stays the game's");
    step();
    check(g_seen_second == kRider, "and the collision works");
    arm();
    check(g_warnings.size() == 1, "said once");

    setup();
    auto no_list = config();
    no_list.push_found = -1;
    kw::mount_contact::arm(7, no_list, &warn);
    check(g_warnings.size() == 1 && pushed(kRider, kMount), "an unknown list keeps the push's half out");

    setup();
    auto unknown = config();
    unknown.actor_state = -1;
    kw::mount_contact::arm(7, unknown, &warn);
    step();
    check(g_warnings.size() == 1, "an unknown actor state offset keeps the collision out");
    untouched("so a mount collides as before");
    check(!pushed(kRider, kMount), "but not the push");

    setup();
    auto no_hits = config();
    no_hits.hit_count = -1;
    kw::mount_contact::arm(7, no_hits, &warn);
    step();
    check(g_warnings.size() == 1 && g_seen_second == kRider && g_seen_hits == g_found,
          "an unknown hit list keeps the sweep's half out, not the second id");

    kw::mount_contact::disarm();
    kw::pairs::publish({});
    std::printf("%d rider mount contact checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
