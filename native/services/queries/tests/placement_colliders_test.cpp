// SPDX-License-Identifier: MIT
// What of the game's colliders stands in a body's way, on the host: the production placement_colliders.cpp over a fake
// overlap call, a fake kiln.spawn that knows who is under whom, and a fake kiln.world that knows what moves by itself. No game.
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <memory>
#include <set>
#include <string_view>
#include <vector>

static int g_checks = 0;
#define CHECK(x)                                                              \
    do {                                                                      \
        ++g_checks;                                                           \
        if (!(x)) {                                                           \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #x); \
            std::exit(1);                                                     \
        }                                                                     \
    } while (0)

#include "../placement_colliders.cpp"
#include "services/game_functions_core.h"
#include "services/kiln_spawn.h"

namespace kq {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 7;
const KilnWorldApi* g_world = nullptr;
const KilnCapsApi* g_caps = nullptr;
bool seh_copy(uintptr_t a, void* out, size_t n) {
    std::memcpy(out, reinterpret_cast<const void*>(a), n);
    return true;
}
}  // namespace kq

namespace {
std::string_view text(KilnStr s) { return {s.ptr, s.len}; }

KilnApi api{};
KilnWorldApi world{};
KilnSpawnApi spawn{};
bool with_spawn = true;
std::map<KilnEntity, KilnEntity> under;  // entity -> what it is under; the entities of this world
std::set<KilnEntity> moving;             // those with a MovementCollider
std::vector<KilnEntity> touched;         // what the box meets; 0: the world itself
uintptr_t physics[4]{0, 0x9000, 0, 0};

kq::VolumeResult ask(std::vector<KilnEntity> met, std::vector<KilnEntity> excluded) {
    touched = std::move(met);
    KilnQueryEntityRequest box{sizeof box, KILN_QUERY_SHAPE_BOX, {10, 2, 20}, {0.5, 1.5, 0.5}, 0, 0, 0};
    return kq::check_collider_volume(box, excluded.data(), static_cast<uint32_t>(excluded.size()));
}
bool free_for(std::vector<KilnEntity> met, std::vector<KilnEntity> excluded) {
    const auto r = ask(std::move(met), std::move(excluded));
    CHECK(r.known);
    return !r.occupied;
}
}  // namespace

int main() {
    namespace gates = kiln::gate::functions;
    kiln::gate::GameFunctionsEnv env{};
    env.side = KILN_SIDE_SERVER;
    env.resolve_symbol = [](void*, std::string_view, uintptr_t* out) { return *out = 0x1000, true; };
    env.feature_on = [](void*, std::string_view) { return true; };
    auto core = std::make_unique<kiln::gate::GameFunctionsCore>(env);
    gates::bind(core->table());
    auto overlap = gates::queries::colliderVolume::set_fake(
        [](void* hits, void*, uint32_t, uint32_t, uint32_t, const void*, const void*, uint8_t) {
            struct { uint8_t* data; size_t count, capacity; void* grow; } out;
            std::memcpy(&out, hits, sizeof out);
            for (size_t i = 0; i < touched.size() && i < out.capacity; ++i) std::memcpy(out.data + i * 104 + 4, &touched[i], 4);
            out.count = touched.size();
            std::memcpy(hits, &out, sizeof out);
            return true;
        });

    api.size = sizeof api;
    api.build_info = [](KilnBuildInfo* out) -> KilnResult { return out->verified = 1, KILN_OK; };
    api.feature = [](KilnStr) { return true; };
    api.constant = [](KilnStr n, int64_t* out) -> KilnResult {
        static const std::map<std::string_view, int64_t> c = {
            {"queries/volume.physics", 8}, {"speed/cast.box", 7}, {"queries/box.mask", 0}, {"queries/box.rotation_w", 28},
            {"queries/box.half", 32}, {"queries/box.bytes", 64}, {"queries/box.max_skin_um", 1000}, {"queries/hit.entity", 4},
            {"queries/hit.stride", 104}};
        const auto it = c.find(text(n));
        return it == c.end() ? KILN_ERR_NOT_FOUND : (*out = it->second, KILN_OK);
    };
    api.on_tick_thread = [] { return true; };
    api.server_world = []() -> uintptr_t { return 0x700000; };
    api.singleton = [](uintptr_t, KilnStr) { return reinterpret_cast<uintptr_t>(physics); };
    api.service = [](KilnStr n, uint32_t) -> const void* { return with_spawn && text(n) == KILN_SPAWN_SERVICE ? &spawn : nullptr; };
    spawn.header = {sizeof spawn, KILN_SPAWN_VERSION};
    spawn.entity_info = [](KilnEntity e, KilnEntitySnapshot* out) -> KilnResult {
        const auto it = under.find(e);
        if (it == under.end()) return KILN_ERR_NOT_FOUND;
        *out = {};
        out->size = sizeof *out;
        out->parent = it->second;
        return KILN_OK;
    };
    world.header = {sizeof world, KILN_WORLD_VERSION};
    world.component_hash = [](KilnStr n) -> uint32_t { return text(n) == "MovementCollider" ? 5u : 6u; };
    world.component = [](KilnEntity e, uint32_t hash, uint32_t* size) -> const void* {
        static const uint8_t some[4]{};
        return hash == 5 && moving.contains(e) ? (*size = sizeof some, some) : nullptr;
    };
    kq::g_api = &api;
    kq::g_world = &world;
    kq::resolve_collider_volume();

    // A flying creature 2030 with a chest, a wing with a feather and a hit shape 2034 a mod gave it, a rider 16 with a lamp.
    // A wolf 40 with its own chest. A part 70 whose creature 71 is gone. A row 81..85 where each is under the one before, 81 under 2030.
    under = {{2030, 0}, {2031, 2030}, {2032, 2030}, {2033, 2032}, {2034, 2030}, {16, 0}, {17, 16}, {40, 0}, {41, 40}, {50, 2030},
             {60, 61}, {61, 60}, {70, 71}, {81, 2030}, {82, 81}, {83, 82}, {84, 83}, {85, 84}};
    moving = {2030, 16, 40, 50};
    CHECK(free_for({}, {2030, 16}));
    CHECK(free_for({2030, 16}, {2030, 16}));
    // Its own hit shapes and what its rider holds come along with it.
    CHECK(free_for({2031, 2032, 2030, 2033, 16, 17}, {2030, 16}));
    CHECK(free_for({17}, {16}));
    CHECK(free_for({2034, 2031}, {2030, 16}));  // a mod's own hit shape is a part like the game's
    // The world itself, a stranger and a stranger's hit shapes stand in the way, also behind the body's own.
    CHECK(!free_for({0}, {2030, 16}));
    CHECK(!free_for({40}, {2030, 16}) && !free_for({41}, {2030, 16}));
    CHECK(!free_for({2031, 41}, {2030, 16}) && !free_for({2031, 0}, {2030, 16}));
    CHECK(!free_for({17}, {2030}));  // the rider isn't left out here
    // What walks by itself counts, though the game has it under the body; and so does one nobody knows.
    CHECK(!free_for({50}, {2030, 16}));
    CHECK(!free_for({99}, {2030, 16}));
    // Two that are under each other end the search, and so do a part whose creature is gone and a row that is too long.
    CHECK(!free_for({60}, {2030, 16}));
    CHECK(!free_for({70}, {2030, 16}));
    CHECK(free_for({84}, {2030, 16}) && !free_for({85}, {2030, 16}));
    // Without anything left out, a body's shapes count.
    CHECK(!free_for({2031}, {}));
    // No kiln.spawn, no kiln.world: only the bodies themselves are left out.
    with_spawn = false;
    CHECK(!free_for({2031}, {2030, 16}) && free_for({2030, 16}, {2030, 16}));
    with_spawn = true;
    kq::g_world = nullptr;
    CHECK(!free_for({2031}, {2030, 16}) && free_for({2030, 16}, {2030, 16}));

    overlap.reset();
    gates::bind(nullptr);
    std::printf("placement colliders: %d checks passed\n", g_checks);
}
