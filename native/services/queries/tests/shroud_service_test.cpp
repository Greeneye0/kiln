// SPDX-License-Identifier: MIT
// Production callbacks and table against a server, its player and a later remote world.
#include <cassert>
#include <cstdio>
#include <cstring>
#include <string_view>
#include "../shroud.cpp"

namespace kq {
KilnOwner g_owner = 17;
const KilnApi* g_api;
const KilnWorldApi* g_world;
Clock now() { return {1, 10, true}; }
bool world_ready(const Clock&) { return true; }
bool seh_copy(uintptr_t from, void* to, size_t n) {
    std::memcpy(to, reinterpret_cast<void*>(from), n);
    return true;
}
}  // namespace kq

namespace {
struct Map {
    uint32_t count = 0;
    uint64_t capacity = 8;
    uint64_t* occupied = &word;
    uint32_t* keys = ids;
    uint64_t word = 0;
    uint32_t ids[8]{};
    bool drawn = false;
    void set(bool clear) {
        count = clear;
        word = clear ? 4 : 0;
        ids[2] = 10;
    }
} server, client;
bool hosting = true, deny_client = false, stop_inside = false;
uint32_t session = 1;
int hooks = 0, writes = 0, steps = 0;
using Update = void (*)(void*);
Update world_fn{}, client_fn{};
void next(void* mapping) {
    ++steps;
    auto& map = *static_cast<Map*>(mapping);
    map.drawn = map.count != 0;
    if (stop_inside) kq::shroud_closed(KILN_WORLD_SERVER, session);
}
}  // namespace

int main() {
    using namespace kq;
    KilnApi api{};
    api.side = []() -> uint32_t { return KILN_SIDE_CLIENT; };
    api.session = [](KilnSessionInfo* s) -> KilnResult {
        s->worlds[0] = hosting ? 11 : 0;
        s->worlds[2] = 12;
        s->sessions[0] = s->sessions[2] = session;
        return KILN_OK;
    };
    api.world = [](uint32_t) -> uintptr_t { return 11; };
    api.on_world_thread = [](uint32_t) { return true; };
    api.singleton = [](uintptr_t, KilnStr name) {
        assert(std::string_view(name.ptr, name.len) == "FogVoxelMapping");
        return reinterpret_cast<uintptr_t>(&server);
    };
    api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        auto key = std::string_view(name.ptr, name.len);
        if (key == "world/shroud.count") *out = offsetof(Map, count);
        else if (key == "world/shroud.capacity") *out = offsetof(Map, capacity);
        else if (key == "world/shroud.occupied") *out = offsetof(Map, occupied);
        else if (key == "world/shroud.keys") *out = offsetof(Map, keys);
        else return KILN_ERR_NOT_FOUND;
        return KILN_OK;
    };
    g_api = &api;
    KilnGateFunctionsApi funcs{};
    funcs.header.size = sizeof funcs;
    funcs.state = [](uint32_t) -> uint32_t { return KILN_GF_STATE_RESOLVED; };
    funcs.call = [](KilnOwner, uint32_t id, KilnCallFrame* frame) -> KilnResult {
        assert(id == gf::world::shroudSet::kStableId && frame->gpr[1] == 10);
        ++writes;
        reinterpret_cast<Map*>(frame->gpr[0])->set(!frame->gpr[2]);
        return KILN_OK;
    };
    funcs.wrap_call = [](KilnOwner, KilnStr name, const KilnHookOrder*, void* fn, void** original, KilnHandle* out) -> KilnResult {
        auto key = std::string_view(name.ptr, name.len);
        if (key == "world.shroudStep#update") world_fn = reinterpret_cast<Update>(fn);
        else {
            assert(key == "world.shroudClientStep#update");
            if (deny_client) return KILN_ERR_UNAVAILABLE;
            client_fn = reinterpret_cast<Update>(fn);
        }
        *original = reinterpret_cast<void*>(&next);
        *out = ++hooks;
        return KILN_OK;
    };
    funcs.unsubscribe = [](KilnHandle) -> KilnResult { --hooks; return KILN_OK; };
    gf::bind(&funcs);

    uint32_t id = 10;
    uint8_t clear = 1, game = 1;
    assert(t_shroud_patches(0, 1, &id, nullptr, 1, &game) == KILN_OK && !game && !hooks && !writes);
    deny_client = true;
    assert(t_shroud_patches(0, 1, &id, &clear, 1, nullptr) == KILN_ERR_UNAVAILABLE && !hooks);
    deny_client = false;
    assert(t_shroud_patches(0, 1, &id, &clear, 1, nullptr) == KILN_OK && hooks == 2);
    world_fn(&server);
    client_fn(&client);
    assert(server.drawn && client.drawn && !server.count && !client.count && writes == 4);
    server.set(true);
    world_fn(&server);
    assert(server.count && server.drawn && writes == 4);
    assert(t_shroud_patches(0, 1, &id, nullptr, 1, &game) == KILN_OK && game);
    clear = 0;
    assert(t_shroud_patches(0, 1, &id, &clear, 1, nullptr) == KILN_OK && hooks == 2);
    stop_inside = true;
    world_fn(&server);
    assert(!hooks && server.count && !server.drawn && writes == 6);
    stop_inside = false;
    hosting = false;
    ++session;
    clear = 1;
    assert(t_shroud_patches(2, 1, &id, &clear, 1, nullptr) == KILN_ERR_NOT_FOUND);
    assert(t_shroud_patches(2, 2, &id, &clear, 1, nullptr) == KILN_OK && hooks == 1);
    shroud_closed(2, 1);
    assert(hooks == 1);
    client_fn(&client);
    assert(client.drawn && !client.count && writes == 8 && steps == 5);
    assert(t_shroud_patches(2, 2, nullptr, nullptr, 0, nullptr) == KILN_OK && !hooks);
    client_fn(&client);  // a call that was on its way in as the hook left
    assert(!client.drawn && steps == 6 && writes == 8);
    std::puts("shroud_service_test passed");
}
