// SPDX-License-Identifier: MIT
// Production readers and independent missing-capture groups on synthetic memory. No game or hook installation.
// Reuse the fake engine dependencies of the payment fixture, but do not run its main or install hooks.
#define main station_layout_unused_payment_fixture
#include "craft_payment_test.cpp"
#undef main
#undef CHECK
#include <array>
#include <map>
#include <set>
#include <string>

// Fault one synthetic native read, not a host SIGSEGV: the existing host guard models SEH with C++ exceptions.
const void* fault_read = nullptr;
extern "C" void* __real_memcpy(void*, const void*, size_t);
extern "C" void* __wrap_memcpy(void* to, const void* from, size_t size) {
    if (fault_read && from == fault_read) RaiseException(0xe1230001, 0, 0, nullptr);
    return __real_memcpy(to, from, size);
}

namespace {
int checks = 0, failed = 0;
#define CHECK(x) do { ++checks; if (!(x)) { ++failed; std::printf("FAIL %d %s\n", __LINE__, #x); } } while (0)
std::set<std::string> reported;
std::map<std::string, uint32_t> reasons;
bool build_enabled = true;
KilnResult KILN_CALL layout_report(KilnOwner, KilnStr name, uint32_t state, uint32_t reason, KilnStr) {
    if (state == KILN_CAP_UNAVAILABLE) {
        reported.emplace(name.ptr, name.len);
        reasons[std::string(name.ptr, name.len)] = reason;
    }
    return KILN_OK;
}
bool KILN_CALL layout_feature(KilnStr name) {
    return std::string_view(name.ptr, name.len) != "crafting.build_sources" || build_enabled;
}
KilnCapsApi layout_caps = [] { KilnCapsApi c{}; c.header = {sizeof c, KILN_CAPS_VERSION}; c.report = &layout_report; return c; }();
const void* KILN_CALL layout_service(KilnStr name, uint32_t) {
    return std::string_view(name.ptr, name.len) == KILN_CAPS_SERVICE ? &layout_caps : nullptr;
}
template<class T> void put(void* p, size_t at, const T& v) { std::memcpy(static_cast<uint8_t*>(p) + at, &v, sizeof v); }
}

int main() {
    using namespace kitems;
    std::map<std::string, int64_t> facts{
        {"stations/tx.bases", 64}, {"stations/tx.arg4", 72}, {"stations/tx.position", 80}, {"stations/tx.mode", 92},
        {"items/tx.flags", 93}, {"stations/setup.bases", 176}, {"stations/setup.position", 208},
        {"stations/setup.network_fuel", 136}, {"crafting/bases.players", 32}, {"crafting/player.permissions", 12},
        {"players/info.handle", 8}, {"crafting/player.stride", 160},
        {"stations/stack.item", 4}, {"stations/stack.count", 12}, {"stations/stack.size", 24},
        {"items/recipe.workshop", 48}, {"items/recipe.levels", 64}, {"items/recipe.npcs", 96},
        {"items/recipe.station_npcs", 40}, {"items/recipe.station_has_npcs", 42},
    };
    const auto valid = facts;
    auto c = [&](const char* key, int64_t* out) {
        const auto it = facts.find(key);
        if (it == facts.end()) return false;
        *out = it->second;
        return true;
    };
    auto load = [&] {
        return std::array<bool, 6>{station_layout::stock(true, c, 512, &G.stock_layout),
            station_layout::preview(true, c, 512, &G.preview_layout), station_layout::fill(true, c, 240, &G.fill_layout),
            station_layout::player(true, c, &G.player_layout), station_layout::stack(true, c, 24, &G.stack_layout),
            resolve_recipe_layout(true, c, &E.recipe_layout)};
    };
    const std::array<bool, 6> on{true, true, true, true, true, true};
    CHECK(load() == on);
    int unavailable_queries = 0;
    const auto unavailable = [&](const char*, int64_t*) { ++unavailable_queries; return false; };
    CHECK(!station_layout::stock(false, unavailable, 512, &G.stock_layout));
    CHECK(!station_layout::preview(false, unavailable, 512, &G.preview_layout));
    CHECK(!station_layout::fill(false, unavailable, 240, &G.fill_layout));
    CHECK(!station_layout::player(false, unavailable, &G.player_layout));
    CHECK(!station_layout::stack(false, unavailable, 24, &G.stack_layout));
    CHECK(!resolve_recipe_layout(false, unavailable, &E.recipe_layout));
    CHECK(unavailable_queries == 0);  // feature checks always precede layout queries
    CHECK(load() == on);
    for (const auto& [name, value] : valid) {
        auto expected = on;
        if (name == "stations/tx.mode") expected[0] = expected[1] = false;
        else if (name.starts_with("stations/tx.")) expected[0] = false;
        else if (name == "items/tx.flags") expected[1] = false;
        else if (name.starts_with("stations/setup.")) expected[2] = false;
        else if (name.starts_with("crafting/") || name == "players/info.handle") expected[3] = false;
        else if (name.starts_with("stations/stack.")) expected[4] = false;
        else expected[5] = false;
        facts.erase(name);
        CHECK(load() == expected);  // a lost capture leaves every unrelated group available
        facts[name] = value;
    }
    facts["stations/tx.position"] = 505;
    CHECK(!load()[0] && G.preview_layout.ok && G.fill_layout.ok);
    facts = valid;
    facts["stations/setup.position"] = 235;
    CHECK(!load()[2] && G.stock_layout.ok && G.preview_layout.ok);
    facts = valid;
    facts["stations/stack.count"] = 22;
    CHECK(!load()[4] && G.fill_layout.ok && G.stock_layout.ok);
    facts = valid;
    facts["stations/stack.size"] = 48;
    CHECK(!load()[4]);  // the existing inline buffer must not be overflowed by a changed stride
    facts = valid;
    CHECK(load() == on);

    G.read = G.fill_ok = G.fill_items_ok = G.control = G.craft_ok = G.registered_ok = true;
    E.tx_ok = E.op_layout_ok = true;
    g_preview_feat = true;
    KilnApi api{}; api.feature = &layout_feature; api.service = &layout_service; g_api = &api;
    struct LostProbe { std::vector<std::string> captures; std::set<std::string> held; };
    std::vector<LostProbe> losses{
        {{"stations/tx.bases", "stations/tx.arg4", "stations/setup.bases"},
         {"stations.craft_sources", "crafting.build_sources", "crafting.respec_sources", "crafting.gem_sources", "crafting.altar_sources", "stations.fill", "stations.fill_items"}},
        {{"stations/tx.position", "stations/setup.position"},
         {"stations.craft_sources", "crafting.build_sources", "crafting.respec_sources", "crafting.gem_sources", "crafting.altar_sources", "stations.fill", "stations.fill_items"}},
        {{"stations/tx.mode"},
         {"stations.craft_sources", "crafting.build_sources", "crafting.respec_sources", "crafting.gem_sources", "crafting.altar_sources", "stations.craft_ui"}},
        {{"stations/setup.network_fuel"}, {"stations.fill", "stations.fill_items"}},
        {{"stations/stack.count"},
         {"stations.craft_sources", "crafting.build_sources", "crafting.respec_sources", "crafting.gem_sources", "crafting.altar_sources", "stations.craft_ui", "stations.fill"}},
    };
    for (const auto& loss : losses) {
        facts = valid;
        for (const auto& name : loss.captures) facts.erase(name);
        load(); reported.clear(); report_station_layouts();
        CHECK(reported == loss.held);  // EXACT production capability set for every service-local lost probe
        CHECK(G.read && G.fill_ok && G.control && G.registered_ok && E.tx_ok && E.op_layout_ok);
    }
    facts = valid; CHECK(load() == on); reported.clear(); report_station_layouts(); CHECK(reported.empty());

    uint8_t tx[512]{};
    const uint64_t bases = 111, arg4 = 222;
    const float position[3]{1, 2, 3};
    put(tx, G.stock_layout.bases, bases); put(tx, G.stock_layout.arg4, arg4);
    std::memcpy(tx + G.stock_layout.position, position, sizeof position);
    tx[G.stock_layout.mode] = 2;
    TxHead head{tx, 0, 0, {}, 0};
    tx_head_impl(&head);
    CHECK(head.bases == bases && head.arg4 == arg4 && head.pos[2] == 3 && head.mode == 2);
    G.stock_layout.ok = false;
    uint32_t native_code = 123;
    CHECK(craft_pay_impl(reinterpret_cast<void*>(1), reinterpret_cast<void*>(1), 1, 1, nullptr, 0, &native_code) == 0);
    CHECK(native_code == 123 && fixture::calls.empty() && G.fill_ok && G.control && G.registered_ok);
    TxHead unread{reinterpret_cast<uint8_t*>(1), 0, 0, {}, 0};
    tx_head_impl(&unread);
    CHECK(unread.bases == 0 && G.fill_ok && G.craft_ok && E.tx_ok);
    G.stock_layout.ok = true;

    uint8_t setup[240]{};
    Run run{};
    run.bases = reinterpret_cast<void*>(bases); run.acc_netfuel = 333;
    E.setup_operator = 200;
    setup_for_fill(run, 1, position, setup);
    CHECK(rd<uint64_t>(setup, G.fill_layout.bases) == bases && rd<uint64_t>(setup, G.fill_layout.network_fuel) == 333);
    CHECK(rd<float>(setup, G.fill_layout.position + sizeof(float) * 2) == 3);
    CHECK(t_fill_flags() & KILN_STATION_FILL_ADD);
    G.fill_layout.ok = false;
    CHECK(t_fill_flags() == 0 && G.stock_layout.ok && G.preview_layout.ok && G.read && G.control && G.craft_ok && E.tx_ok);
    G.fill_layout.ok = true;
    G.stack_layout.ok = false;
    CHECK((t_fill_flags() & KILN_STATION_FILL_ITEM) && !(t_fill_flags() & KILN_STATION_FILL_ADD));
    CHECK(G.fill_ok && G.fill_items_ok && G.registered_ok && G.control && E.tx_ok);
    RawCosts unread_costs{reinterpret_cast<const uint8_t*>(1), nullptr, 0, {}, {}, 0};
    costs_impl(&unread_costs);
    CHECK(unread_costs.n == 0);
    G.stack_layout.ok = true;
    uint8_t lines[48]{};
    put(lines, G.stack_layout.item, uint32_t{7}); put(lines, G.stack_layout.count, uint32_t{3});
    put(lines, G.stack_layout.stride + G.stack_layout.item, uint32_t{8});
    put(lines, G.stack_layout.stride + G.stack_layout.count, uint32_t{4});
    struct { const uint8_t* p; uint64_t n; } list{lines, 2};
    RawCosts costs{reinterpret_cast<const uint8_t*>(&list), nullptr, 0, {}, {}, 0};
    costs_impl(&costs);
    CHECK(costs.n == 2 && costs.item[0] == 7 && costs.item[1] == 8 && costs.count[0] == 3 && costs.count[1] == 4);

    uint8_t system[64]{}, infos[320]{};
    put(system, G.player_layout.infos, static_cast<const uint8_t*>(infos));
    put(infos, 160, uint32_t{2}); put(infos, 160 + G.player_layout.session, uint32_t{123});
    infos[160 + G.player_layout.permissions] = 2;
    SourcePlayerJob player{system, 2, 0, false};
    source_player_impl(&player);
    CHECK(player.ok && player.session == 123 && player_may_access_impl(system, 2));
    uint32_t session = 0;
    reported.clear(); reasons.clear();
    CHECK(source_player(system, 2, &session) && session == 123);
    CHECK(!source_player(nullptr, 2, &session) && !source_player(system, 1, &session));
    CHECK(reported.empty());  // no player record is not a native fault
    fault_read = system + G.player_layout.infos;
    session = 456;
    CHECK(!source_player(system, 2, &session) && session == 456);
    CHECK(reported == std::set<std::string>{"crafting.build_sources"});
    CHECK(reasons["crafting.build_sources"] == KILN_CAP_REASON_FAULTED);
    CHECK(G.fill_ok && G.control && G.craft_ok && E.tx_ok);  // unrelated readers remain usable
    reported.clear(); reasons.clear(); build_enabled = false;
    CHECK(!source_player(system, 2, &session) && reported.empty());  // no report for an absent build feature
    fault_read = nullptr; build_enabled = true;
    CHECK(source_player(system, 2, &session) && session == 123);
    G.player_layout.ok = false;
    CHECK(!player_may_access_impl(reinterpret_cast<void*>(1), 2) && G.fill_ok && G.control && E.tx_ok);
    G.player_layout.ok = true;

    uint8_t recipe[256]{}, station[64]{};
    for (unsigned i = 0; i < 3; ++i) put(recipe, E.recipe_layout.levels + i * sizeof(uint32_t), uint32_t{7 + i});
    put(recipe, E.recipe_layout.npcs, uint32_t{4});
    CHECK(recipe_station(E.recipe_layout, recipe, station, sizeof station));
    CHECK(rd<uint32_t>(station, 0) == 7 && rd<uint32_t>(station, 8) == 8 && rd<uint32_t>(station, 16) == 9);
    CHECK(rd<uint16_t>(station, E.recipe_layout.station_npcs) == 4 && station[E.recipe_layout.station_has_npcs] == 1);
    E.recipe_layout.station_has_npcs = 41;
    CHECK(!recipe_station(E.recipe_layout, recipe, station, sizeof station));
    E.recipe_layout.ok = false;
    CHECK(!recipe_station(E.recipe_layout, reinterpret_cast<const uint8_t*>(1), station, sizeof station) && E.tx_ok && E.op_layout_ok);
    // A base lookup has three outcomes. Only the game's 0x1f means the player's storage is known empty.
    api.session = &::session; api.on_tick_thread = &tick_thread; api.singleton = &::singleton;
    uint8_t records[0x200]{};
    G.bases_count = 0x100; G.stride = 0x80; G.stock_items = 0x108; G.stock_items_count = 0x110;
    G.stock_water = 0x118; G.stock_water_count = 0x120; G.aabb_y = 0x134; G.zone_mask_rel = 0x20;
    put(records, G.bases_count, uint32_t{1});
    fixture::bases = records; g_scanned = true;
    KilnStationBase result{}; result.size = sizeof result;
    KilnVec3 point{};
    gf_test_shim::reset();
    CHECK(t_base_at_position(&point, &result) == KILN_ERR_INTERNAL); // no Gate binding
    CHECK(base_index_at(records, point) == -1);
    static BaseHit answer{};
    auto lookup = gf::stations::baseAtPosition::set_fake([](void* out, void*, const void*) -> void* {
        *static_cast<BaseHit*>(out) = answer;
        return out;
    });
    CHECK(t_base_at_position(&point, &result) == KILN_OK && result.index == 0);
    answer.index = 1;
    CHECK(t_base_at_position(&point, &result) == KILN_ERR_INTERNAL);
    CHECK(t_base_at(1, &result) == KILN_ERR_NOT_FOUND); // indexed access retains its contract
    answer.index = KILN_STATIONS_MAX_BASES;
    CHECK(t_base_at_position(&point, &result) == KILN_ERR_INTERNAL);
    answer.error = 0x16;
    CHECK(t_base_at_position(&point, &result) == KILN_ERR_INTERNAL);
    answer.error = 0x1f;
    CHECK(t_base_at_position(&point, &result) == KILN_ERR_NOT_FOUND);
    CHECK(base_index_at(records, point) == -1);
    put(records, G.bases_count, uint32_t{0});
    CHECK(t_base_at_position(&point, &result) == KILN_ERR_NOT_FOUND);
    fault_read = records + G.bases_count;
    CHECK(t_base_at_position(&point, &result) == KILN_ERR_UNAVAILABLE);
    fault_read = nullptr;
    put(records, G.bases_count, uint32_t{1});
    uint32_t total = 99;
    KilnEntity stock[] = {1201, 1202}, first{};
    CHECK(t_base_storage(0, nullptr, 0, &total) == KILN_OK && total == 0);
    put(records, G.stock_items_count, uint64_t{2});
    CHECK(t_base_storage(0, &first, 1, &total) == KILN_ERR_UNAVAILABLE && total == 0);
    put(records, G.stock_items, reinterpret_cast<uintptr_t>(stock));
    CHECK(t_base_storage(0, &first, 1, &total) == KILN_ERR_BUFFER_TOO_SMALL && total == 2 && first == stock[0]);
    // Player storage holders use ordinary inventory flags. A private entry outside the requested prefix still
    // invalidates the stock list. The water list is independent.
    StorageGuards guards{};
    guards.contains = [](uint32_t id) { return id == 1202; };
    storage_guards.store(&guards);
    first = 0;
    CHECK(t_base_storage(0, &first, 1, &total) == KILN_ERR_UNAVAILABLE && total == 0 && first == 0);
    CHECK(t_base_storage(0, nullptr, 0, &total) == KILN_ERR_UNAVAILABLE && total == 0);
    put(records, G.stock_water, reinterpret_cast<uintptr_t>(stock));
    put(records, G.stock_water_count, uint64_t{1});
    CHECK(t_base_water(0, &first, 1, &total) == KILN_OK && total == 1 && first == stock[0]);
    storage_guards.store(nullptr);
    fixture::bases = nullptr;
    std::printf("station layout runtime: %d checks, %d failed\n", checks, failed);
    return failed ? 1 : 0;
}
