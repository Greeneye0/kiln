// SPDX-License-Identifier: MIT
// A rider whose head is in rock is not teleported away: the production hook over the real dispatcher and the real
// recovery core, with a stand-in for the game's step that asks its rock check and starts the emergency teleport.
#include <cstdio>
#include <cstring>
#include <string>
#include <string_view>
#include <vector>

#include "../../rules/tests/stubs/fake_gf.h"
#include "game_functions/world.g.h"

#include "../rider_recovery.h"
#include "../rider_rock_check.h"

namespace gf = kiln::gate::functions;

namespace {
constexpr int kStorage = 0x40, kKind = 0x10;
constexpr uint32_t kRider = 16, kStranger = 55;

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

// The game's own check: whether this point is in rock.
bool g_in_rock = true;
int g_asked = 0;
bool rock(void*, const void*, const void*, void*) {
    ++g_asked;
    return g_in_rock;
}

gf::CallResult<void*> entity_id(void* ctx, void* out) {
    *static_cast<uint32_t*>(out) = static_cast<Ctx*>(ctx)->entity;
    return {KILN_OK, out};
}

// One step of a player who counts as falling: true when the game starts its emergency teleport.
bool teleported(uint32_t player, const Job& job = g_server_job) {
    Ctx ctx{&job, player};
    int actor = 0, transform = 0, grid = 0;
    const auto answer = gf::world::insideVoxelCollision::invoke_for_test(&ctx, &actor, &transform, &grid);
    check(answer.ok(), "the check answers");
    return answer.value;
}

// The recovery core over a game in which nothing goes wrong; the rider stands when `stands` says so.
struct Game {
    bool stands = false;
    bool qualified(const kw::recover::Key&) const { return true; }
    KilnHandle acquire(const kw::recover::Key&, const kw::rider_identity::AdmittedRider&) const { return 9; }
    bool protected_now(KilnHandle) const { return true; }
    kw::recover::Live live(const kw::recover::Key&, kw::rider_identity::AdmittedRider& r) const {
        if (!r.bound()) r = {0, 64, 7, 12, 0, 0, kw::rider_identity::RiderSource::player};
        return kw::recover::Live::Same;
    }
    kw::recover::Place place(const kw::recover::Key&, kw::recover::Destination, uint32_t, KilnHandle) const {
        return kw::recover::Place::Pending;
    }
    bool settled(const kw::recover::Key&) const { return false; }
    bool placement_refused(const kw::recover::Key&) const { return false; }
    bool standing_here(const kw::recover::Key&, const kw::recover::Key&, bool) const { return stands; }
    bool on_ground(const kw::recover::Key&, const kw::recover::Key&, bool) const { return false; }
    bool in_air(const kw::recover::Key&) const { return true; }
    kw::recover::Body look(const kw::recover::Key&, const kw::recover::Key&, const kw::recover::Key*, uint32_t) const {
        return kw::recover::Body::Clear;
    }
    void set_falling(KilnHandle, bool) const {}
    void abandon(const kw::recover::Key&) const {}
    void release(KilnHandle) const {}
    void forget(const kw::recover::Key&) const {}
};
kw::recover::Recovery g_recovery;
bool in_care(KilnEntity rider) { return g_recovery.in_care(rider); }

kiln_rules_test::GfHost g_gf;
gf::ScopedFake g_fake_entity, g_fake_rock;
std::vector<std::string> g_warnings;
void warn(const char* text) { g_warnings.emplace_back(text); }

// A fresh dispatcher in which the named symbol is not found.
void setup(std::string_view missing = {}) {
    kw::rock_check::disarm();
    g_fake_entity.reset();
    g_fake_rock.reset();
    g_warnings.clear();
    g_gf.custom_resolve = [missing = std::string(missing)](std::string_view name, uintptr_t* out) {
        if (name == missing) return false;
        if (name == "world/InsideVoxelCollision") *out = 0x1000;
        else if (name == "world/CurrentEntityId") *out = 0x2000;
        else return false;
        return true;
    };
    g_gf.rebuild();
    g_fake_entity = gf::world::currentEntityId::set_fake(&entity_id);
    g_fake_rock = gf::world::insideVoxelCollision::set_fake(&rock);
}

kw::rock_check::Config config() { return {&g_world, kStorage, kKind, &in_care}; }
void arm() { kw::rock_check::arm(7, config(), &warn); }

constexpr kw::recover::Key kKey{kRider, 3, 11, 12};
}  // namespace

int main() {
    g_server[kStorage + kKind] = 0;
    g_client[kStorage + kKind] = 1;
    g_world = reinterpret_cast<uintptr_t>(g_server);
    Game game;

    setup();
    check(teleported(kRider), "without the hook a rider with the head in rock is teleported");
    arm();
    check(g_warnings.empty(), "with the check found nothing is said");
    const int installs = g_gf.installs.load();
    arm();
    check(g_gf.installs.load() == installs && installs == 1, "arming again hooks nothing twice");
    check(teleported(kRider) && teleported(kStranger), "nobody rides: every answer is the game's");

    // One step in rock is enough for the game, so the ride is covered from its first step to the last.
    const auto ride = g_recovery.begin(kKey, 1, game, {{8000, 1, 11, 0}, KILN_ATTACH_TARGET_POINT, 0, 3});
    check(ride != 0, "the rider boards");
    g_asked = 0;
    for (uint32_t clock = 1; clock < 1000; clock += 7) {
        g_recovery.tick(clock, game);
        check(!teleported(kRider), "a rider in rock stays");
    }
    check(g_asked == 0, "and the game's check does not even run");
    check(teleported(kStranger) && g_asked == 1, "a player who isn't riding gets the game's answer");
    g_in_rock = false;
    check(!teleported(kStranger) && !teleported(kRider), "outside rock everybody's answer is no");
    g_in_rock = true;

    // The same id in a client's world is somebody else.
    check(teleported(kRider, g_client_job), "a client's world is left alone");
    g_world = 0;
    check(teleported(kRider), "and so is every world without a server world");
    g_world = reinterpret_cast<uintptr_t>(g_server);

    // Getting off: still no while the rider comes down, and the game's own rescue again once they stand.
    check(g_recovery.prepare(ride, false, 1000, game), "the rider gets off");
    check(!teleported(kRider), "still on the seat in this step");
    g_recovery.detached(ride, game);
    check(!teleported(kRider), "off the seat, maybe still in the rock");
    g_recovery.tick(1001, game);
    check(!teleported(kRider), "and while they come down");
    game.stands = true;
    g_recovery.tick(1002, game);
    check(teleported(kRider), "standing: the game's rescue works again");
    game.stands = false;

    // The world stops in the middle of a ride.
    check(g_recovery.begin(kKey, 2, game) != 0 && !teleported(kRider), "the rider boards again");
    g_recovery.world_stopped();
    check(teleported(kRider), "nobody stays in care after the world stopped");

    // A build without the check, or without the entity id: one line, and everything as the game does it.
    check(g_recovery.begin(kKey, 3, game) != 0, "a rider on such a build");
    for (const std::string_view gone : {"world/InsideVoxelCollision", "world/CurrentEntityId"}) {
        setup(gone);
        const int before = g_gf.installs.load();
        arm();
        arm();
        check(g_warnings.size() == 1 && g_warnings[0].find("world.rider_rock_check") != std::string::npos, "said once");
        check(g_gf.installs.load() == before, "and nothing is hooked");
    }
    for (int unknown = 0; unknown < 2; ++unknown) {
        setup();
        auto layout = config();
        (unknown ? layout.world_storage : layout.storage_kind) = -1;
        kw::rock_check::arm(7, layout, &warn);
        check(g_warnings.size() == 1 && teleported(kRider), "an unknown storage layout keeps the hook out");
    }
    setup();
    g_gf.fail_all = true;
    arm();
    g_gf.fail_all = false;
    check(g_warnings.size() == 1 && teleported(kRider), "a refused hook is said once, and the ride goes on without it");

    kw::rock_check::disarm();
    std::printf("%d rider rock check checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
