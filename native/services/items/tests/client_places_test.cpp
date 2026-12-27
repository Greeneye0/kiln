// SPDX-License-Identifier: MIT
// kiln.places.client itself (client_places.cpp) over a fake KilnApi and a client's memory: nothing is read until a mod
// asks, graves and altars, unknown (never "none") where it cannot tell, and nothing left over from a world that was left.
// Linux host: no game.
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string_view>

#include "client_places.cpp"

#define CHECK(x)                                                        \
    do {                                                                \
        if (!(x)) {                                                     \
            std::fprintf(stderr, "%s:%d: %s\n", __FILE__, __LINE__, #x); \
            std::exit(1);                                               \
        }                                                               \
    } while (0)

namespace {

int lookups = 0, warnings = 0;
bool client_thread = true;
uintptr_t client_world = 0x10000;
uint32_t side_now = KILN_SIDE_CLIENT;
const KilnClientPlacesApi* table = nullptr;

// G38UiPlayData: the graves' and the altar list's {data, count}
alignas(16) uint8_t play[0x100], graves_data[4 * 0xA0], records[2 * 0xBC8], first[2 * 0x48], second[1 * 0x48];
uint8_t* singleton_now = play;

struct Constant {
    const char* name;
    int64_t value;
};
constexpr Constant kConstants[] = {
    {"places/client.altar_permissions", 0x10},
    {"places/client.graves", 0x40},       {"places/client.altars", 0x80},         {"places/client.grave_stride", 160},
    {"places/client.grave_position", 16}, {"places/client.base_stride", 3016},    {"places/client.base_altars", 40},
    {"places/client.base_altar_count", 48}, {"places/client.altar_stride", 72},   {"places/client.altar_entity", 0},
    {"places/client.altar_position", 40}, {"places/client.altar_preferred", 64},   {"places/client.tracked_quest", 0x20},
};
bool quest_feature = true;

KilnResult KILN_CALL fake_constant(KilnStr name, int64_t* out) {
    for (const Constant& c : kConstants)
        if (std::string_view(name.ptr, name.len) == c.name) return *out = c.value, KILN_OK;
    return KILN_ERR_NOT_FOUND;
}
bool KILN_CALL fake_feature(KilnStr name) { return quest_feature || std::string_view(name.ptr, name.len) != "places.client.quest"; }
uint32_t KILN_CALL fake_side() { return side_now; }
bool KILN_CALL fake_on_thread(uint32_t) { return client_thread; }
uintptr_t KILN_CALL fake_world(uint32_t) { return client_world; }
uintptr_t KILN_CALL fake_singleton(uintptr_t, KilnStr name) {
    ++lookups;
    return std::string_view(name.ptr, name.len) == "G38UiPlayData" ? reinterpret_cast<uintptr_t>(singleton_now) : 0;
}
void KILN_CALL fake_log(KilnOwner, int level, KilnStr) { warnings += level == KILN_LOG_WARN; }
KilnResult KILN_CALL fake_register(KilnOwner, KilnStr, const void* t) {
    table = static_cast<const KilnClientPlacesApi*>(t);
    return KILN_OK;
}

template <class T>
void put(uint8_t* base, size_t at, T v) {
    std::memcpy(base + at, &v, sizeof v);
}

void place(uint8_t* at, double x, double y, double z) {
    put(at, 0, static_cast<int64_t>(x * 4294967296.0));
    put(at, 8, static_cast<int64_t>(y * 4294967296.0));
    put(at, 16, static_cast<int64_t>(z * 4294967296.0));
}

void altar(uint8_t* at, uint32_t entity, double x, uint8_t preferred) {
    put(at, 0, entity);
    place(at + 40, x, 300.0, x + 1);
    put(at, 64, preferred);
}

void list(size_t at, const void* data, uint64_t count) {
    put(play, at, reinterpret_cast<uintptr_t>(data));
    put(play, at + 8, count);
}

}  // namespace

int main() {
    KilnApi api{};
    api.size = sizeof api;
    api.constant = &fake_constant;
    api.feature = &fake_feature;
    api.side = &fake_side;
    api.on_world_thread = &fake_on_thread;
    api.world = &fake_world;
    api.singleton = &fake_singleton;
    api.log = &fake_log;
    api.register_service = &fake_register;

    // two slots in use, one empty between them
    place(graves_data + 16, 100.5, 40.0, 200.25);
    place(graves_data + 2 * 0xA0 + 16, 5000.0, 90.0, 6000.0);
    list(0x40, graves_data, 3);
    // two records: a base with two altars, a base with one
    altar(first, 71, 1000.0, 0);
    altar(first + 0x48, 72, 1100.0, 1);
    altar(second, 0, 2000.0, 0);
    put(records, 40, reinterpret_cast<uintptr_t>(first));
    put(records, 48, uint64_t{2});
    put(records, 0xBC8 + 40, reinterpret_cast<uintptr_t>(second));
    put(records, 0xBC8 + 48, uint64_t{1});
    list(0x80, records, 2);

    client_places::publish(&api, 7);
    CHECK(table && table->header.size == sizeof(KilnClientPlacesApi) && lookups == 0);  // nothing until a mod asks
    uint8_t open = 1;
    CHECK(table->altar_rename(71, nullptr, 0, &open) == KILN_ERR_NOT_FOUND && !open);
    play[0x10] = 0x10;
    CHECK(client_places::allowed(reinterpret_cast<uintptr_t>(play), 71));
    CHECK(!client_places::allowed(reinterpret_cast<uintptr_t>(play), 99));
    CHECK(table->altar_rename(71, nullptr, 0, nullptr) == KILN_ERR_UNAVAILABLE);  // no game functions
    play[0x10] = 0;
    lookups = 0;

    KilnClientPlace out[8];
    out[0].size = sizeof(KilnClientPlace);
    uint32_t n = 99;
    CHECK(table->graves(out, 8, &n) == KILN_OK && n == 2 && lookups == 1);
    CHECK(out[0].x == 100.5 && out[0].y == 40.0 && out[0].z == 200.25 && out[0].entity == 0 && out[0].flags == 0);
    CHECK(out[1].x == 5000.0);
    CHECK(table->graves(nullptr, 0, &n) == KILN_ERR_BUFFER_TOO_SMALL && n == 2);

    CHECK(table->altars(out, 8, &n) == KILN_OK && n == 3);
    CHECK(out[0].entity == 71 && out[0].x == 1000.0 && out[0].z == 1001.0 && out[0].flags == 0);
    CHECK(out[1].entity == 72 && out[1].flags == KILN_CLIENT_PLACE_PREFERRED_SPAWN);
    CHECK(out[2].entity == 0 && out[2].x == 2000.0);

    // an empty list is an answer: no grave, no altar
    list(0x40, nullptr, 0);
    list(0x80, nullptr, 0);
    CHECK(table->graves(out, 8, &n) == KILN_OK && n == 0);
    CHECK(table->altars(out, 8, &n) == KILN_OK && n == 0);

    // a changed layout is unknown, with one line in the log, never an empty list
    list(0x40, graves_data, 65);
    CHECK(table->graves(out, 8, &n) == KILN_ERR_NOT_FOUND && n == 0 && warnings == 1);
    list(0x40, nullptr, 2);
    CHECK(table->graves(out, 8, &n) == KILN_ERR_NOT_FOUND && warnings == 1);
    place(graves_data + 16, -5.0, -5.0, -5.0);
    place(graves_data + 2 * 0xA0 + 16, -1.0, -1.0, -1.0);
    list(0x40, graves_data, 3);
    CHECK(table->graves(out, 8, &n) == KILN_ERR_NOT_FOUND);  // slots, and none reads as a place
    list(0x80, records, 1);
    put(records, 48, uint64_t{257});
    CHECK(table->altars(out, 8, &n) == KILN_ERR_NOT_FOUND && n == 0);
    put(records, 48, uint64_t{2});

    // no world, no G38UiPlayData: unknown, and the world before is never read again
    client_world = 0;
    const int before = lookups;
    CHECK(table->altars(out, 8, &n) == KILN_ERR_NOT_FOUND && n == 0 && lookups == before);
    client_world = 0x20000;
    singleton_now = nullptr;
    CHECK(table->altars(out, 8, &n) == KILN_ERR_NOT_FOUND && n == 0);
    singleton_now = play;
    CHECK(table->altars(out, 8, &n) == KILN_OK && n == 2);  // read anew, nothing was kept

    client_thread = false;
    CHECK(table->graves(out, 8, &n) == KILN_ERR_WRONG_THREAD);
    client_thread = true;
    out[0].size = 8;
    CHECK(table->graves(out, 8, &n) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(table->graves(out, 8, nullptr) == KILN_ERR_INVALID_ARGUMENT);

    // the tracked quest: read when asked, 0 for none, unknown without a world
    uint32_t quest = 7;
    put(play, 0x20, uint32_t{0x1234});
    CHECK(table->tracked_quest(&quest) == KILN_OK && quest == 0x1234);
    put(play, 0x20, uint32_t{0});
    CHECK(table->tracked_quest(&quest) == KILN_OK && quest == 0);
    client_world = 0, quest = 7;
    CHECK(table->tracked_quest(&quest) == KILN_ERR_NOT_FOUND && quest == 0);
    client_world = 0x20000;
    client_thread = false;
    CHECK(table->tracked_quest(&quest) == KILN_ERR_WRONG_THREAD);
    client_thread = true;
    CHECK(table->tracked_quest(nullptr) == KILN_ERR_INVALID_ARGUMENT);
    // a build where the quest is not found keeps graves and altars
    quest_feature = false;
    client_places::publish(&api, 7);
    out[0].size = sizeof(KilnClientPlace);
    CHECK(table->tracked_quest(&quest) == KILN_ERR_UNAVAILABLE && table->graves(out, 8, &n) != KILN_ERR_UNAVAILABLE);
    quest_feature = true;

    // a dedicated server registers the table and reads nothing
    side_now = KILN_SIDE_SERVER;
    client_places::g_known = false;
    client_places::publish(&api, 7);
    out[0].size = sizeof(KilnClientPlace);
    CHECK(table->graves(out, 8, &n) == KILN_ERR_UNAVAILABLE && table->altars(out, 8, &n) == KILN_ERR_UNAVAILABLE &&
          table->tracked_quest(&quest) == KILN_ERR_UNAVAILABLE);

    std::puts("client_places_test: ok");
    return 0;
}
