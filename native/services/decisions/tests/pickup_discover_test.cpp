// SPDX-License-Identifier: MIT
// Host test of kiln.decisions' walk-over pickup discovery and metadata caching on the real decisions.cpp, pickup.cpp,
// metadata.h, pickup_discover.h and entity_changes.h: tests/run.sh. Counts world->find calls, component/position
// samples, and Table publications across steady-state steps, entity churn, new drops appearing in the current step,
// moved drops, reused entity IDs (with new and identical SpawnTime), teleports, rollbacks, unsubscribe/resubscribe,
// ring overflow, and fallback mode (red on the uncached base, green after).
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <string_view>
#include <vector>

#include "../decisions.cpp"
#include "../pickup.cpp"
#include "../../world/entity_changes.h"

namespace kiln::decisions::seh {
bool counter(uintptr_t address, uint32_t* out) {
    if (!address || !out) return false;
    std::memcpy(out, reinterpret_cast<const void*>(address), sizeof *out);
    return true;
}
bool call(void (*body)(void*), void* ctx, unsigned long*) {
    body(ctx);
    return true;
}
}  // namespace kiln::decisions::seh

namespace kiln::decisions::death_producer {
void ready() {}
bool arm() { return false; }
bool pending() { return false; }
bool installed() { return false; }
bool usable() { return false; }
bool busy() { return false; }
bool try_clear() { return true; }
void clear() {}
void discover(std::vector<uint32_t>&) {}
void window_begin(uint64_t, uint64_t) {}
void world_stopped() {}
KilnResult set_guard(KilnOwner, KilnDeathGuardFn) { return KILN_ERR_UNAVAILABLE; }
void retire_owner(KilnOwner) {}
std::string why_not() { return "host test"; }
uint32_t why_not_reason() { return 0; }
}  // namespace kiln::decisions::death_producer

namespace kiln::decisions::build_producer {
bool arm() { return false; }
bool busy() { return false; }
void clear() {}
void discover(std::vector<uint32_t>&) {}
bool pending() { return false; }
void ready() {}
bool try_clear() { return true; }
bool usable() { return false; }
std::string why_not() { return "host test"; }
uint32_t why_not_reason() { return 0; }
void window_begin(uint64_t, uint64_t) {}
void world_stopped() {}
}  // namespace kiln::decisions::build_producer

namespace kiln::decisions::component_changes {
KilnResult register_table(const KilnApi*, KilnOwner) { return KILN_OK; }
void ready(bool) {}
void at_exit() {}
}  // namespace kiln::decisions::component_changes

namespace {

int g_pass = 0, g_fail = 0;
#define CHECK(x) ((x) ? ++g_pass : (++g_fail, std::printf("FAIL line %d: %s\n", __LINE__, #x)))

constexpr uint32_t kHashZone = 0x788ba736u;
constexpr uint32_t kHashRange = 0x11112222u;
constexpr uint32_t kHashItem = 0x33334444u;
constexpr uint32_t kHashSpawnTime = 0x55556666u;

struct FakeEntity {
    uint32_t incarnation = 0;
    bool has_zone = false;
    bool has_spawn = true;
    uint64_t spawn_time = 100;
    bool has_pos = true;
    KilnVec3 pos{0, 0, 0};
    uint32_t range_buf[4]{};  // receiver at +4
    uint32_t item_buf[8]{};   // item id at +0, amount u16 at +6
};

struct FakeWorldStorage {
    uint8_t pad[64]{};
    uint32_t next_id = 50000;
};

struct FakeWorld {
    FakeWorldStorage storage{};
    kw::entity_changes::Log changes;
    bool use_change_feed = false;
    bool find_unavailable = false;
    bool reverse_slots = false;
    bool list_unavailable = false;
    uint32_t serial = 0;
    uint64_t epoch = 1;
    uint64_t step = 1;
    uint32_t background_entities = 20000;  // entities without PickupItemZone
    std::map<uint32_t, FakeEntity> entities;
    std::vector<KilnPlayer> players;

    // Counters checked by the tests (no wall-clock limits)
    uint64_t change_reads = 0;
    uint64_t find_calls = 0;
    uint64_t exists_calls = 0;
    uint64_t spawn_reads = 0;
    uint64_t zone_reads = 0;
    uint64_t pos_reads = 0;
    uint64_t table_publishes = 0;

    void reset_counts() {
        find_calls = exists_calls = spawn_reads = zone_reads = pos_reads = table_publishes = 0;
    }

    uint32_t total_entity_count() const { return background_entities + static_cast<uint32_t>(entities.size()); }

    uint32_t spawn_bg() {
        ++background_entities;
        const uint32_t id = ++storage.next_id;
        changes.record(id, KILN_WORLD_CHANGE_BORN);
        return id;
    }
    void retire_bg(uint32_t id) {
        if (background_entities > 0) --background_entities;
        changes.record(id, KILN_WORLD_CHANGE_RETIRED);
    }

    void add_drop(uint32_t id, uint64_t spawn_time, double x, double y, double z, bool bump_next_id = true) {
        FakeEntity e;
        e.incarnation = ++serial;
        e.has_zone = true;
        e.has_spawn = true;
        e.spawn_time = spawn_time;
        e.has_pos = true;
        e.pos = {x, y, z};
        e.item_buf[0] = 0x1234;
        e.item_buf[1] = (1u << 16);
        entities[id] = e;
        if (bump_next_id && id >= storage.next_id) storage.next_id = id + 1;
        changes.record(id, KILN_WORLD_CHANGE_BORN);
    }

    void add_non_zone(uint32_t id, uint64_t spawn_time, double x, double y, double z) {
        FakeEntity e;
        e.has_zone = false;
        e.has_spawn = true;
        e.spawn_time = spawn_time;
        e.has_pos = true;
        e.pos = {x, y, z};
        entities[id] = e;
        if (id >= storage.next_id) storage.next_id = id + 1;
        changes.record(id, KILN_WORLD_CHANGE_BORN);
    }

    void attach_zone(uint32_t id) {
        entities[id].has_zone = true;
        changes.record(id, KILN_WORLD_CHANGE_COMPONENT_ADDED);
    }

    void remove_entity(uint32_t id) {
        entities.erase(id);
        changes.record(id, KILN_WORLD_CHANGE_RETIRED);
    }

    void add_player(uint32_t id, uint32_t handle, uint64_t joined, double x, double y, double z) {
        FakeEntity e;
        e.has_zone = false;
        e.has_spawn = false;
        e.has_pos = true;
        e.pos = {x, y, z};
        entities[id] = e;
        KilnPlayer pl{};
        pl.size = sizeof pl;
        pl.entity = id;
        pl.slot = id - 1;
        pl.state = KILN_PLAYER_IN_GAME;
        pl.flags = KILN_PLAYER_FROM_RECORDS | KILN_PLAYER_HAS_POSITION;
        pl.handle = handle;
        pl.joined_step = joined;
        pl.position = {x, y, z};
        players.push_back(pl);
    }

    void move_player(uint32_t id, double x, double y, double z) {
        if (auto it = entities.find(id); it != entities.end()) it->second.pos = {x, y, z};
        for (auto& pl : players)
            if (pl.entity == id) pl.position = {x, y, z};
    }
};

FakeWorld* g_fw_ptr = nullptr;
const kiln::decisions::Table* g_last_table = nullptr;

uint32_t KILN_CALL w_component_hash(KilnStr s) {
    std::string_view sv(s.ptr, s.len);
    if (sv == "PickupItemZone") return kHashZone;
    if (sv == "DynamicIsPlayerInRange") return kHashRange;
    if (sv == "DynamicRuntimePickupItem") return kHashItem;
    if (sv == "SpawnTime") return kHashSpawnTime;
    return 0x99999999u;
}

const void* KILN_CALL w_component(KilnEntity entity, uint32_t hash, uint32_t* out_size) {
    if (out_size) *out_size = 0;
    auto& fw = *g_fw_ptr;
    auto it = fw.entities.find(entity);
    if (it == fw.entities.end()) {
        if (hash == kHashZone) ++fw.zone_reads;
        return nullptr;
    }
    if (hash == kHashZone) {
        ++fw.zone_reads;
        if (!it->second.has_zone) return nullptr;
        static const uint64_t dummy = 0;
        if (out_size) *out_size = 8;
        return &dummy;
    }
    if (hash == kHashSpawnTime) {
        ++fw.spawn_reads;
        if (!it->second.has_spawn) return nullptr;
        if (out_size) *out_size = 8;
        return &it->second.spawn_time;
    }
    if (hash == kHashRange) {
        if (out_size) *out_size = sizeof(it->second.range_buf);
        return it->second.range_buf;
    }
    if (hash == kHashItem) {
        if (out_size) *out_size = sizeof(it->second.item_buf);
        return it->second.item_buf;
    }
    return nullptr;
}

bool KILN_CALL w_exists(KilnEntity entity) {
    ++g_fw_ptr->exists_calls;
    return g_fw_ptr->entities.count(entity) != 0;
}

KilnResult KILN_CALL w_position(KilnEntity entity, KilnVec3* out) {
    ++g_fw_ptr->pos_reads;
    auto it = g_fw_ptr->entities.find(entity);
    if (it == g_fw_ptr->entities.end() || !it->second.has_pos) return KILN_ERR_NOT_FOUND;
    *out = it->second.pos;
    return KILN_OK;
}

KilnResult KILN_CALL w_find(uint32_t hash, KilnEntity* out, uint32_t capacity, uint32_t* out_count) {
    ++g_fw_ptr->find_calls;
    if (g_fw_ptr->find_unavailable) return KILN_ERR_UNAVAILABLE;
    uint32_t n = 0;
    for (const auto& [id, ent] : g_fw_ptr->entities) {
        if (hash == kHashZone && !ent.has_zone) continue;
        if (n < capacity) out[n] = id;
        ++n;
    }
    if (g_fw_ptr->reverse_slots) std::reverse(out, out + std::min(n, capacity));
    if (out_count) *out_count = n;
    return n > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

uint32_t KILN_CALL w_entity_count() { return g_fw_ptr->total_entity_count(); }

int32_t KILN_CALL ch_read(uint64_t* epoch, uint64_t* cursor, KilnWorldEntityChange* out, uint32_t cap, uint32_t* n) {
    ++g_fw_ptr->change_reads;
    return g_fw_ptr->changes.read(epoch, cursor, out, cap, n);
}

KilnResult KILN_CALL p_list(uint32_t, KilnPlayer* out, uint32_t cap, uint32_t* out_count) {
    if (g_fw_ptr->list_unavailable) return KILN_ERR_UNAVAILABLE;
    const uint32_t n = static_cast<uint32_t>(g_fw_ptr->players.size());
    if (out_count) *out_count = n;
    for (uint32_t i = 0; i < std::min(n, cap); ++i) out[i] = g_fw_ptr->players[i];
    return n > cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

KilnResult KILN_CALL p_get(KilnEntity entity, KilnPlayer* out) {
    for (const auto& pl : g_fw_ptr->players) {
        if (pl.entity == entity) {
            *out = pl;
            return KILN_OK;
        }
    }
    return KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL clk_get(KilnWindowStateV1* out) {
    *out = KilnWindowStateV1{};
    out->size = sizeof *out;
    out->world_epoch = g_fw_ptr->epoch;
    out->step = g_fw_ptr->step;
    out->phase = KILN_WINDOW_PRE;
    out->world_thread = 1;
    return KILN_OK;
}

KilnApi g_test_api{};
KilnWorldApi g_test_world{};
KilnPlayersApi g_test_players{};
KilnWindowClockApiV1 g_test_clock{};
KilnWorldChangesInternalApi g_test_changes{
    {sizeof(KilnWorldChangesInternalApi), KILN_WORLD_CHANGES_INTERNAL_VERSION}, &ch_read,
};

void setup_service(FakeWorld& fw, bool with_change_feed) {
    using namespace kiln::decisions;
    g_fw_ptr = &fw;
    fw.use_change_feed = with_change_feed;
    if (with_change_feed) fw.changes.start();

    g_test_api = KilnApi{};
    g_test_api.size = sizeof g_test_api;
    g_test_api.log = [](KilnOwner, int32_t, KilnStr) {};
    g_test_api.server_world = []() -> uintptr_t { return reinterpret_cast<uintptr_t>(&g_fw_ptr->storage); };
    g_test_api.world = [](uint32_t kind) -> uintptr_t {
        return kind == KILN_WORLD_SERVER ? reinterpret_cast<uintptr_t>(&g_fw_ptr->storage) : 0;
    };
    g_test_api.service = [](KilnStr, uint32_t) -> const void* { return nullptr; };

    g_test_world = KilnWorldApi{};
    g_test_world.header = {sizeof g_test_world, KILN_WORLD_VERSION};
    g_test_world.component_hash = &w_component_hash;
    g_test_world.component = &w_component;
    g_test_world.exists = &w_exists;
    g_test_world.position = &w_position;
    g_test_world.find = &w_find;
    g_test_world.entity_count = &w_entity_count;

    g_test_players = KilnPlayersApi{};
    g_test_players.header = {sizeof g_test_players, KILN_PLAYERS_VERSION};
    g_test_players.list = &p_list;
    g_test_players.get = &p_get;

    g_test_clock = KilnWindowClockApiV1{};
    g_test_clock.header = {sizeof g_test_clock, KILN_WINDOW_CLOCK_VERSION};
    g_test_clock.get = &clk_get;

    g_api = &g_test_api;
    g_owner = 1;
    g_world = &g_test_world;
    g_players = &g_test_players;
    g_clock = &g_test_clock;
    g_spawn_time_hash = kHashSpawnTime;
    g_storage_offset = 0;
    g_counter_offset = static_cast<int64_t>(offsetof(FakeWorldStorage, next_id));
    g_counter = CounterWatch{};
    g_budget_exceeded.store(false);
    if (!g_broker) g_broker = new Broker();
    g_metadata.set_sampler(&sample, nullptr);
    g_metadata.clear();
    g_on.store(true);

    pickup_producer::g_zone_hash = kHashZone;
    pickup_producer::g_range_hash = kHashRange;
    pickup_producer::g_item_hash = kHashItem;
    pickup_producer::g_players = &g_test_players;
    pickup_producer::g_changes = with_change_feed ? &g_test_changes : nullptr;
    static KilnWorldLifetimeInternalApi life{};
    life.current = [](KilnEntity e, uint32_t* serial) -> KilnResult {
        *serial = g_fw_ptr->entities.at(e).incarnation;
        return *serial ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
    pickup_producer::g_lifetime = with_change_feed ? &life : nullptr;
    pickup_producer::g_arm.ready();
    pickup_producer::g_arm.prepare(true, [](std::string&) { return true; });
    pickup_producer::clear();

    d_attach(99);
    KilnDecisionInterestV1 interest{};
    interest.size = sizeof interest;
    interest.kind = KILN_DECISION_WALKOVER;
    interest.all_entities = 1;
    CHECK(d_interest(99, &interest) == KILN_OK);
    g_last_table = host::table().get();
}

void run_step() {
    using namespace kiln::decisions;
    d_window_begin(g_fw_ptr->epoch, g_fw_ptr->step);
    const Table* now = host::table().get();
    if (now != g_last_table) {
        ++g_fw_ptr->table_publishes;
        g_last_table = now;
    }
    d_window_end(g_fw_ptr->epoch, g_fw_ptr->step);
    ++g_fw_ptr->step;
}

void test_steady_state_no_drops(bool with_feed) {
    FakeWorld fw;
    setup_service(fw, with_feed);
    fw.add_player(1, 10, 1, 100.0, 10.0, 100.0);
    fw.add_player(2, 11, 1, 105.0, 10.0, 100.0);
    fw.add_player(3, 12, 1, 110.0, 10.0, 100.0);
    run_step();  // initial sync
    fw.reset_counts();

    for (int i = 0; i < 120; ++i) {
        if (with_feed) {
            // Simulate continuous unrelated gameplay churn (arrows, VFX, streaming) every step!
            const uint32_t bg = fw.spawn_bg();
            if (i % 2 == 0) fw.retire_bg(bg);
        }
        run_step();
    }
    auto t = kiln::decisions::host::table();
    CHECK(t->find(1) != nullptr && t->find(2) != nullptr && t->find(3) != nullptr);
    CHECK(fw.find_calls == (with_feed ? 2u : 120u));  // audit once a second, or the full compatibility path
    CHECK(fw.exists_calls == 0);     // position() succeeds -> skips redundant exists()
    CHECK(fw.table_publishes == 0);  // no rows changed -> zero Table allocations
    std::printf("steady_no_drops(feed=%d): find=%llu exists=%llu spawn=%llu pos=%llu zone=%llu tables=%llu\n",
                with_feed ? 1 : 0, (unsigned long long)fw.find_calls, (unsigned long long)fw.exists_calls,
                (unsigned long long)fw.spawn_reads, (unsigned long long)fw.pos_reads,
                (unsigned long long)fw.zone_reads, (unsigned long long)fw.table_publishes);
}

void test_static_drops_and_dynamic_events(bool with_feed) {
    FakeWorld fw;
    setup_service(fw, with_feed);
    fw.add_player(1, 10, 1, 0.0, 0.0, 0.0);
    // 2 near drops + 498 far static drops (200+ m away)
    fw.add_drop(2000, 100, 5.0, 0.0, 0.0);
    fw.add_drop(2001, 100, 10.0, 0.0, 0.0);
    for (uint32_t i = 2; i < 500; ++i)
        fw.add_drop(2000 + i, 100, 200.0 + i, 0.0, 200.0);

    run_step();  // initial sync
    auto t0 = kiln::decisions::host::table();
    CHECK(t0->rows.size() == 501);  // 500 drops + 1 player
    CHECK(t0->find(2000) != nullptr && t0->find(2499) != nullptr);

    // Cross one audit before measuring.
    for (int i = 0; i < 65; ++i) run_step();
    fw.reset_counts();

    // 100 quiet steps (with unrelated entity churn when feed is active)
    for (int i = 0; i < 100; ++i) {
        if (with_feed) fw.spawn_bg();
        run_step();
    }
    std::printf("static_500_drops(feed=%d, 100 steps): find=%llu spawn=%llu pos=%llu tables=%llu\n",
                with_feed ? 1 : 0, (unsigned long long)fw.find_calls, (unsigned long long)fw.spawn_reads,
                (unsigned long long)fw.pos_reads, (unsigned long long)fw.table_publishes);
    CHECK(fw.find_calls == (with_feed ? 1u : 100u));
    CHECK(fw.spawn_reads == (with_feed ? 600u : 50100u));  // one audit plus the player, or full sampling
    CHECK(fw.pos_reads == 50100u);  // Position is the step-start position, even after an instant move.
    CHECK(fw.table_publishes == 0);                       // nothing changed (base: 100)

    // 1. Drop appears in THIS VERY STEP
    fw.reset_counts();
    fw.add_drop(3000, 500, 1.0, 0.0, 0.0);
    run_step();
    auto t1 = kiln::decisions::host::table();
    CHECK(t1->find(3000) != nullptr && t1->find(3000)->position[0] == 1.0);
    if (with_feed) CHECK(fw.find_calls == 0);  // exact birth feed needed zero full scans

    // 2. Near drop moves
    fw.entities[2000].pos = {3.5, 0.0, 0.0};
    run_step();
    auto t2 = kiln::decisions::host::table();
    CHECK(t2->find(2000) != nullptr && t2->find(2000)->position[0] == 3.5);

    // 3. Player teleports 500 m directly onto far drop 2499 (which also moved)
    fw.entities[2499].pos = {699.5, 0.0, 200.0};
    fw.move_player(1, 699.0, 0.0, 200.0);
    run_step();
    auto t3 = kiln::decisions::host::table();
    CHECK(t3->find(2499) != nullptr && std::abs(t3->find(2499)->position[0] - 699.5) < 1e-6);

    // 4. Entity ID reused with new SpawnTime
    const uint64_t old_serial = t3->find(3000)->key.life_serial;
    fw.reset_counts();
    fw.remove_entity(3000);
    fw.add_drop(3000, 999, 2.0, 0.0, 0.0);
    run_step();
    auto t4 = kiln::decisions::host::table();
    CHECK(t4->find(3000) != nullptr && t4->find(3000)->key.life_serial != old_serial && t4->find(3000)->position[0] == 2.0);
    if (with_feed) CHECK(fw.find_calls == 0);

    if (with_feed) {
        // 5. Same-step explicit-ID reuse with IDENTICAL SpawnTime, identical entity_count, identical next_id
        const uint64_t s_before = t4->find(3000)->key.life_serial;
        fw.reset_counts();
        fw.remove_entity(3000);
        fw.add_drop(3000, 999, 4.0, 0.0, 0.0, /*bump_next_id=*/false);
        run_step();
        auto t4b = kiln::decisions::host::table();
        CHECK(fw.find_calls == 0);
        CHECK(t4b->find(3000) != nullptr && t4b->find(3000)->key.life_serial != s_before && t4b->find(3000)->position[0] == 4.0);

        // 6. Component PickupItemZone added to an existing entity via queue_add
        fw.add_non_zone(4000, 700, 698.0, 0.0, 200.0);
        run_step();
        CHECK(kiln::decisions::host::table()->find(4000) == nullptr);
        fw.reset_counts();
        fw.attach_zone(4000);
        run_step();
        CHECK(fw.find_calls == 0);
        CHECK(kiln::decisions::host::table()->find(4000) != nullptr);
    }

    // 7. World entity counter rolls back -> old serials voided, drops re-discovered cleanly
    const uint64_t pre_rollback_serial = kiln::decisions::host::table()->find(2000)->key.life_serial;
    fw.storage.next_id = 100;  // went backwards!
    run_step();
    auto t5 = kiln::decisions::host::table();
    CHECK(t5->find(2000) != nullptr && t5->find(2000)->key.life_serial != pre_rollback_serial);
    CHECK(t5->find(2499) != nullptr && t5->find(3000) != nullptr);
}

void test_feed_resync_suspend_and_unsubscribe() {
    FakeWorld fw;
    setup_service(fw, /*with_change_feed=*/true);
    fw.add_player(1, 10, 1, 0.0, 0.0, 0.0);
    fw.add_drop(2000, 100, 1.0, 0.0, 0.0);
    run_step();
    CHECK(kiln::decisions::host::table()->find(2000) != nullptr);

    // Overflow the 8192-entry ring in a single step -> triggers 1 RESYNC full find and catches the late drop.
    fw.reset_counts();
    for (uint32_t i = 0; i < 8200; ++i) fw.spawn_bg();
    fw.add_drop(60000, 200, 2.0, 0.0, 0.0);
    run_step();
    CHECK(fw.find_calls == 1);
    CHECK(kiln::decisions::host::table()->find(60000) != nullptr);

    // Observer suspends mid-world -> the full scan resumes immediately.
    fw.reset_counts();
    fw.changes.stop();
    run_step();
    CHECK(fw.find_calls == 1);
    fw.add_drop(60001, 201, 3.0, 0.0, 0.0);
    run_step();
    CHECK(fw.find_calls == 2);
    CHECK(kiln::decisions::host::table()->find(60001) != nullptr);

    // An inactive observer must go straight from find to the metadata sampler. Do not
    // drain and resnapshot the same inactive feed, or sort a second time before metadata.
    fw.change_reads = 0;
    for (int i = 0; i < 20; ++i) run_step();
    CHECK(fw.change_reads <= 20 && fw.find_calls == 22);
    fw.reverse_slots = true;
    std::vector<uint32_t> wanted, reborn;
    std::vector<kiln::decisions::StaticHint> hints;
    kiln::decisions::pickup_producer::discover(fw.epoch, fw.step, wanted, hints, reborn);
    CHECK(wanted == std::vector<uint32_t>({1, 60001, 60000, 2000}) && hints.empty() && reborn.empty());
    const auto previous = kiln::decisions::host::table();
    fw.remove_entity(2000);
    fw.add_drop(2000, 100, 4, 0, 0, false);
    fw.changes.start();
    run_step();
    CHECK(kiln::decisions::host::table()->find(2000)->key.life_serial != previous->find(2000)->key.life_serial);
    CHECK(kiln::decisions::host::table()->find(60000)->key.life_serial == previous->find(60000)->key.life_serial);
    fw.reset_counts();
    run_step();
    CHECK(fw.find_calls == 0);

    // Unsubscribe and re-subscribe: drops added while unsubscribed are discovered on resubscribe
    KilnDecisionInterestV1 off{};
    off.size = sizeof off;
    off.kind = KILN_DECISION_WALKOVER;
    off.all_entities = 0;
    CHECK(kiln::decisions::d_interest(99, &off) == KILN_OK);
    fw.add_drop(60002, 202, 4.0, 0.0, 0.0);
    run_step();
    KilnDecisionInterestV1 on{};
    on.size = sizeof on;
    on.kind = KILN_DECISION_WALKOVER;
    on.all_entities = 1;
    CHECK(kiln::decisions::d_interest(99, &on) == KILN_OK);
    run_step();
    CHECK(kiln::decisions::host::table()->find(60002) != nullptr);
}

void test_rescan() {
    using namespace kiln::decisions;
    FakeWorld fw;
    setup_service(fw, true);
    fw.add_player(1, 10, 1, 0, 0, 0);
    fw.add_drop(2000, 100, 0, 0, 0);
    fw.add_non_zone(2001, 100, 0, 0, 0);
    fw.find_unavailable = true;
    run_step();  // the world isn't published yet
    CHECK(!host::table()->find(2000));
    fw.find_unavailable = false;
    run_step();
    CHECK(host::table()->find(2000));
    // An engine program, not kiln.world's queue_add. No counters move.
    fw.entities[2001].has_zone = true;
    fw.entities[2000].has_zone = false;
    fw.reset_counts();
    for (int i = 0; i < 60; ++i) run_step();
    CHECK(host::table()->find(2001) && !host::table()->find(2000));
    CHECK(fw.find_calls == 1);
    // With neither observer the same count/next-id pair can hide a new drop.
    fw.changes.stop();
    run_step();
    fw.remove_entity(2001);
    fw.add_drop(2002, 102, 0, 0, 0, false);
    run_step();
    CHECK(host::table()->find(2002) && !host::table()->find(2001));
}

void test_far_drop_moves_to_player(bool roster_fails) {
    using namespace kiln::decisions;
    FakeWorld fw;
    setup_service(fw, true);
    fw.add_player(1, 10, 1, 0, 0, 0);
    for (uint32_t i = 0; i < 100; ++i) fw.add_drop(3000 + i, 100, 500 + i, 0, 0);
    for (int i = 0; i < 130; ++i) run_step();
    const auto old = host::table();
    fw.list_unavailable = roster_fails;
    for (auto& [id, e] : fw.entities)
        if (e.has_zone) e.pos.x = 1;
    run_step();
    const auto table = host::table();
    CHECK(table->rows.size() == 101 && table->find(1) && table->find(3000));
    CHECK(std::all_of(table->rows.begin(), table->rows.end(), [](const Row& row) {
        return row.key.entity == 1 || row.position[0] == 1;
    }));
    CHECK(old->find(3000) && old->find(3000)->position[0] == 500);
}

void test_same_id_after_lost_history() {
    using namespace kiln::decisions;
    FakeWorld fw;
    setup_service(fw, true);
    fw.add_player(1, 10, 1, 0, 0, 0);
    fw.add_drop(2000, 100, 1, 0, 0);
    fw.add_drop(2001, 100, 1, 0, 0);
    run_step();
    const auto old = host::table();
    fw.remove_entity(2000);
    fw.add_drop(2000, 100, 1, 0, 0, false);
    for (uint32_t i = 0; i < 8200; ++i) fw.spawn_bg();
    run_step();
    const auto now = host::table();
    CHECK(now->find(2000) && now->find(2000)->key.life_serial != old->find(2000)->key.life_serial);
    CHECK(now->find(2001) && now->find(2001)->key.life_serial == old->find(2001)->key.life_serial);
    // The same risk on the exact step of the periodic audit.
    for (int i = 0; i < 59; ++i) run_step();
    fw.remove_entity(2000);
    fw.add_drop(2000, 100, 1, 0, 0, false);
    run_step();
    CHECK(host::table()->find(2000)->key.life_serial != now->find(2000)->key.life_serial);
}

void test_first_visit_and_cancel(bool roster_fails) {
    using namespace kiln::decisions;
    namespace producer = kiln::decisions::pickup_producer;
    FakeWorld fw;
    setup_service(fw, true);
    run_step();
    fw.add_player(1, 10, fw.step, 0, 0, 0);
    fw.list_unavailable = roster_fails;
    fw.add_drop(2000, 100, 1, 0, 0);
    auto& d = fw.entities.at(2000);
    d.range_buf[1] = 1;
    g_gate.set_layout(8, 0);
    producer::g_drop.amount = 6;
    producer::g_drop.source_item = 8;
    producer::g_drop.receiver_at = 0x40;
    producer::g_drop.feedback_at = 0x48;
    const auto storage = reinterpret_cast<uintptr_t>(&fw.storage) + 8;
    auto* job = &storage;
    uint64_t stack[10]{};
    stack[8] = 1;
    const uint8_t* slice[] = {nullptr, reinterpret_cast<const uint8_t*>(d.item_buf)};
    KilnRegisters regs{};
    regs.rdx = reinterpret_cast<uintptr_t>(&job);
    regs.r8 = reinterpret_cast<uintptr_t>(slice);
    regs.rsp = reinterpret_cast<uintptr_t>(stack);
    producer::PickupEntryEv event(&regs, 0);
    producer::HookPorts visit{event, 2000};  // CurrentEntityId already resolved
    auto& exposures = producer::g_exposures;
    auto& b = host::broker();
    auto next_request = [&]() {
        KilnDecisionRequestV1 r{};
        uint64_t batch = 0;
        uint32_t count = 0;
        CHECK(b.begin_requests(&batch, &count) == KILN_OK && count == 1);
        CHECK(b.read_requests(batch, &r, 1, sizeof r, &count) == KILN_OK);
        CHECK(b.ack_requests(batch, fw.step) == KILN_OK);
        return r;
    };
    d_window_begin(fw.epoch, fw.step);
    CHECK(host::table()->find(1) && host::table()->find(1)->key.player_handle == 10);
    CHECK(exposures.visit(visit, b) == pickup::Visit::Refuse);
    d_window_end(fw.epoch, fw.step);
    const auto r = next_request();
    CHECK(r.capture_step == fw.step && r.actor.entity == 1 && r.subject.entity == 2000);
    CHECK(r.payload.pickup.raw_count == 1 && r.payload.pickup.position[0] == 1);
    KilnDecisionAnswerV1 a{};
    a.size = sizeof a;
    a.kind = r.kind;
    a.request_id = r.request_id;
    a.world_epoch = fw.epoch;
    CHECK(b.answer(a, nullptr, ++fw.step) == KILN_OK);
    d_window_begin(fw.epoch, fw.step);
    CHECK(exposures.visit(visit, b) == pickup::Visit::Refuse && b.active_count() == 0);
    d_window_end(fw.epoch, fw.step);
    d.item_buf[1] = 3u << 16;
    d.item_buf[0] = 0x4321;
    d_window_begin(fw.epoch, ++fw.step);
    CHECK(exposures.visit(visit, b) == pickup::Visit::Refuse);
    const auto changed = next_request();
    CHECK(changed.payload.pickup.raw_count == 3 && changed.payload.pickup.item_id == 0x4321);
    CHECK(changed.exposure_epoch != r.exposure_epoch && changed.subject.life_serial == r.subject.life_serial);
    d_window_end(fw.epoch, fw.step);
    CHECK(d_detach(99) == KILN_OK);
}

void test_budget_overflow_and_recovery() {
    FakeWorld fw;
    setup_service(fw, /*with_change_feed=*/true);
    fw.add_player(1, 10, 1, 0.0, 0.0, 0.0);
    for (uint32_t i = 0; i <= KILN_DECISIONS_MAX_METADATA; ++i)
        fw.add_drop(100000 + i, 100, 10.0, 0.0, 0.0);
    run_step();
    CHECK(!kiln::decisions::host::holding());
    CHECK(kiln::decisions::host::table()->rows.empty());
    // Shrink back below budget: holding resumes and drops are populated
    fw.remove_entity(100000);
    fw.remove_entity(100001);
    run_step();
    CHECK(kiln::decisions::host::holding());
    CHECK(kiln::decisions::host::table()->find(100002) != nullptr);
}

}  // namespace

int main() {
    test_steady_state_no_drops(false);
    test_steady_state_no_drops(true);
    test_static_drops_and_dynamic_events(false);
    test_static_drops_and_dynamic_events(true);
    test_feed_resync_suspend_and_unsubscribe();
    test_rescan();
    test_far_drop_moves_to_player(false);
    test_far_drop_moves_to_player(true);
    test_same_id_after_lost_history();
    test_first_visit_and_cancel(false);
    test_first_visit_and_cancel(true);
    test_budget_overflow_and_recovery();
    std::printf("pickup_discover_test: %d PASS, %d FAIL\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
