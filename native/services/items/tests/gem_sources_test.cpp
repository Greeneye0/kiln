// SPDX-License-Identifier: MIT
// GitHub #210: Shroud Forge Insert and Upgrade essence from the player's links registered with KILN_CRAFT_SOURCE_GEMS,
// on the real kiln-items glue: registration and source_stock's gems rows (excluding base Magic chests in a base, all
// Gems links outside a base), gems_sources_resolve and gems_server_pre, craft_pay_impl's kPayGems branch (wilds forge
// outside any base, base forge bag->base->links, trampoline-safe gems/PayLines scoping, explicit GemPayer coexistence
// via gems_in_routed_pay), and client set_gem_stock forwarding to kiln.ui.values + AvailableListRet display.
#include "gf_test_shim.h"
#include "../stations.cpp"
#include "station_layout_fixture.h"
#include <cstdarg>
#include <map>
#include <string>

namespace fixture {
std::map<uint32_t, std::map<uint32_t, uint32_t>> inventory;
bool server_storage = true, routed_pay = false;
uint8_t stock_error = 0x1f;
std::vector<uint32_t> paid, calls, stock_list;
void* bases = nullptr;
bool in_base = false;
void* expected_tx = nullptr;
bool wrong_tx = false;
// kiln.ui.values stand-in recording gemforge_linked_stock calls
struct LinkedCall { uint32_t on; std::vector<std::pair<uint32_t, uint32_t>> rows; };
std::vector<LinkedCall> uv_calls;
KilnResult uv_result = KILN_OK;
}  // namespace fixture

namespace kitems {
Engine E{};
bool gems_in_routed_pay() { return fixture::routed_pay; }
KilnResult basestock_server_lists(uint8_t*, uint32_t, uint32_t* a, uint8_t*, uint32_t, uint32_t* r) {
    if (a) *a = 0; if (r) *r = 0; return KILN_ERR_UNAVAILABLE;
}
KilnResult basestock_set_remote(const uint8_t*, uint32_t, const uint8_t*, uint32_t) { return KILN_ERR_UNAVAILABLE; }
int32_t basestock_placed_deposit(uint32_t) { return -1; }
KilnResult KILN_CALL dyes_set_stock(KilnEntity, const KilnStationStack*, uint32_t) { return KILN_ERR_UNAVAILABLE; }
const char* const kAccNames[A_COUNT] = {};
const uint32_t kAccHashes[A_COUNT] = {};
uint32_t stamp_for(uint32_t, uint32_t) { std::abort(); }
KilnResult gear_read(KilnEntity, uint32_t, KilnItemsGearState*) { std::abort(); }
void tx_op_list(const uint8_t*, const uint8_t**, uint64_t*) { std::abort(); }
bool commit_rolls_back(const uint8_t*) { std::abort(); }
bool access_from_tx_reads(void*, Access*, TxWhy*) { std::abort(); }
bool verify_access(const uint64_t*, const int*, const int*, const int*, void*, Access*, bool*, char*, unsigned long*) { std::abort(); }
void abandon_tx(uint8_t*) { std::abort(); }
bool note_wanted() { return false; }
NoteLease::~NoteLease() {}
void NoteLease::begin(const Access&, const uint32_t*, uint32_t) { std::abort(); }
void NoteLease::end(const Access&) { std::abort(); }
bool run_move(const Access&, const MoveJob&, uint8_t*, KilnItemsMoveResult*, unsigned long*) { std::abort(); }
void items_count_move(bool) { std::abort(); }
bool read_fuel(uintptr_t, void*, KilnEntity, int32_t*, int32_t*, bool*, unsigned long*) { std::abort(); }
uint64_t items_next_ticket() { std::abort(); }
bool read_inventory(uintptr_t, void*, KilnEntity e, ReadOut* out, unsigned long*) {
    out->found = fixture::inventory.count(e) != 0;
    out->written = 0;
    out->info.initialized = out->found;
    for (auto [item, count] : fixture::inventory[e])
        if (count && out->written < out->capacity) {
            auto& slot = out->slots[out->written++];
            slot = {};
            slot.item = item;
            slot.count = count;
        }
    return true;
}
uintptr_t items_server_world() { return 1; }
std::vector<std::string> logs;
void items_log(int, const char* fmt, ...) {
    char b[1024]; va_list a; va_start(a, fmt); std::vsnprintf(b, sizeof b, fmt, a); va_end(a);
    logs.emplace_back(b);
}
uint64_t current_step() { return 1; }
const KilnApi* items_api() { return g_api; }
KilnOwner items_owner() { return 10; }
// Fail the full check here to prove GemAction takes the two inventory reads, like respec and building.
bool access_from_tx(void*, Access* out) { *out = {}; return false; }
bool access_from_tx_reads(void*, Access* out) { *out = {}; return fixture::server_storage; }
bool setup_flags(const Access&, KilnEntity e, uint8_t* flags) { *flags = e <= 1023 ? 1 : 0; return fixture::inventory.count(e) != 0; }
bool read_pages(const Access&, KilnEntity e, PageSet* out, bool* initialized) {
    *out = {};
    *initialized = fixture::inventory.count(e) != 0;
    if (!*initialized) return false;
    out->n = 1;
    out->p[0].entity = e;
    size_t i = 0;
    for (auto [item, count] : fixture::inventory[e]) {
        if (i == 8) break;
        out->p[0].s[i++] = {0, item, count, 0};
    }
    return true;
}
void player_guard(const Access&, KilnEntity e, PlayerGuard* out) { *out = {}; out->is_player = e <= 1023; }
bool inventory_matches(uintptr_t, KilnEntity e, uint32_t, bool* match, unsigned long*) { *match = e > 1023 && fixture::inventory.count(e); return true; }
}  // namespace kitems

namespace {
using namespace kitems;
BaseHit* __fastcall base_at(BaseHit* hit, void*, const float*) { *hit = {}; hit->error = fixture::in_base ? 0 : 0x1f; return hit; }
void __fastcall base_stock(StockErr* err, StockLists* stock, uint64_t, uint64_t, void*, uint32_t) {
    *err = {}; err->error = fixture::stock_error; *stock = {};
    if (!err->error) { stock->items = fixture::stock_list.data(); stock->nitems = fixture::stock_list.size(); }
}
PayOut* __fastcall pay(PayOut* out, void* tx, uint32_t entity, uint32_t item, uint32_t n) {
    if (tx != fixture::expected_tx) fixture::wrong_tx = true;
    fixture::calls.push_back(entity);
    auto& count = fixture::inventory[entity][item];
    const auto take = std::min(n, count);
    count -= take;
    if (take) fixture::paid.push_back(entity);
    *out = {};
    out->left = n - take;
    return out;
}
PtrSize* __fastcall component(PtrSize* out, uintptr_t, uint32_t, uint32_t) { *out = {}; return out; }
bool KILN_CALL tick_thread() { return true; }
uintptr_t KILN_CALL singleton(uintptr_t, KilnStr name) {
    return std::string_view(name.ptr, name.len) == "PlayerBasesSystemServer" ? reinterpret_cast<uintptr_t>(fixture::bases) : 0;
}
KilnResult KILN_CALL session(KilnSessionInfo* info) { info->state = KILN_SESSION_DEDICATED; return KILN_OK; }
KilnResult KILN_CALL position(KilnEntity e, KilnVec3* out) { *out = {}; return e == 1 && fixture::in_base ? KILN_OK : KILN_ERR_NOT_FOUND; }

std::map<uintptr_t, int> raw_links;
std::vector<uintptr_t> foreign;
uintptr_t fake_caller_ret = 0;
uint32_t fake_avail_game = 0;
uint32_t __fastcall fake_avail_orig(uint32_t, const void*, const void*) { return fake_avail_game; }
void* __fastcall fake_pay_lines_orig(void* out, void*, void*, uint32_t, uint32_t) { return out; }
KilnResult KILN_CALL raw_hook(KilnOwner, uintptr_t target, const KilnHookOrder*, void*, void** next, KilnHandle* h) {
    ++raw_links[target];
    *next = target == g_avail_fn ? reinterpret_cast<void*>(&fake_avail_orig) : reinterpret_cast<void*>(&fake_pay_lines_orig);
    *h = 200 + target;
    return KILN_OK;
}
uintptr_t KILN_CALL hook_caller(KilnHandle) { return fake_caller_ret; }
KilnResult KILN_CALL revoke(KilnHandle) { return KILN_OK; }
KilnResult KILN_CALL code_state(uintptr_t at, size_t n, uint32_t* state, uint64_t* generation) {
    *state = KILN_CODE_ORIGINAL; *generation = 0;
    for (uintptr_t f : foreign) if (f >= at && f - at < n) *state = KILN_CODE_FOREIGN;
    return KILN_OK;
}
KilnHooksApi hooks = [] {
    KilnHooksApi t{};
    t.header = {sizeof t, KILN_HOOKS_VERSION};
    t.raw_detour = &raw_hook;
    t.caller = &hook_caller;
    t.revoke = &revoke;
    t.code_state = &code_state;
    return t;
}();

std::map<std::string, uint32_t> lowered;
KilnResult KILN_CALL report(KilnOwner, KilnStr feature, uint32_t, uint32_t reason, KilnStr) {
    lowered[std::string(feature.ptr, feature.len)] = reason;
    return KILN_OK;
}
KilnCapsApi caps = [] { KilnCapsApi t{}; t.header = {sizeof t, KILN_CAPS_VERSION}; t.report = &report; return t; }();

KilnResult KILN_CALL uv_linked_stock(uint32_t on, const KilnUiGemForgeStock* rows, uint32_t count) {
    fixture::LinkedCall c{on, {}};
    for (uint32_t i = 0; i < count; ++i) c.rows.emplace_back(rows[i].item, rows[i].count);
    fixture::uv_calls.push_back(std::move(c));
    return fixture::uv_result;
}
KilnUiValuesApi uv_api = [] {
    KilnUiValuesApi t{};
    t.header = {sizeof t, KILN_UI_VALUES_VERSION};
    t.gemforge_linked_stock = &uv_linked_stock;
    return t;
}();

const void* KILN_CALL service(KilnStr name, uint32_t) {
    const std::string s(name.ptr, name.len);
    if (s == KILN_HOOKS_SERVICE) return &hooks;
    if (s == KILN_CAPS_SERVICE) return &caps;
    if (s == KILN_UI_VALUES_SERVICE) return &uv_api;
    if (s == KILN_GATE_FUNCTIONS_SERVICE) return gf_test_shim::api();
    return nullptr;
}
uint32_t side_now = KILN_SIDE_SERVER;
uint32_t KILN_CALL side() { return side_now; }
std::map<std::string, uintptr_t> symbols;
bool feat_on = true;
KilnResult KILN_CALL get_symbol(KilnStr n, uintptr_t* out) {
    const auto it = symbols.find(std::string(n.ptr, n.len));
    if (it == symbols.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}
bool KILN_CALL get_feature(KilnStr n) { return std::string_view(n.ptr, n.len) == "crafting.gem_sources" && feat_on; }
KilnApi api = [] {
    KilnApi a{};
    a.size = sizeof a;
    a.on_tick_thread = &tick_thread;
    a.singleton = &singleton;
    a.session = &session;
    a.service = &service;
    a.side = &side;
    a.symbol = &get_symbol;
    a.feature = &get_feature;
    return a;
}();

int fail = 0, pass = 0;
#define CHECK(c) do { if (c) ++pass; else { ++fail; std::printf("FAIL line %d: %s\n", __LINE__, #c); } } while (0)
}  // namespace

int main() {
    g_api = &api; g_owner = 10;
    gf_test_shim::reset();
    gf_test_shim::state().auto_resolve_fakes = false;
    auto fk_pay = gf::gems::payMaterial::set_fake([](void* o, void* t, uint32_t e, uint32_t it, uint32_t n) -> void* {
        return pay(static_cast<PayOut*>(o), t, e, it, n);
    });
    auto fk_stock = gf::stations::baseStockForPlayer::set_fake([](void* e, void* s, uint64_t a, uint64_t b, void* c, uint32_t d) {
        base_stock(static_cast<StockErr*>(e), static_cast<StockLists*>(s), a, b, c, d);
    });
    auto fk_base_at = gf::stations::baseAtPosition::set_fake([](void* h, void* b, const void* p) -> void* {
        return base_at(static_cast<BaseHit*>(h), b, static_cast<const float*>(p));
    });
    auto fk_comp = gf::world::getComponent::set_fake([](void* o, void* w, uint32_t h, uint32_t e) -> void* {
        return component(static_cast<PtrSize*>(o), reinterpret_cast<uintptr_t>(w), h, e);
    });
    auto fk_avail = gf::stations::clientUiAvailableCount::set_fake([](uint32_t it, const void* v, const void* m) -> uint32_t {
        return fake_avail_orig(it, v, m);
    });
    auto fk_pay_lines = gf::gems::payLines::set_fake([](void* o, void* a, void* b, uint32_t c, uint32_t d) -> void* {
        return fake_pay_lines_orig(o, a, b, c, d);
    });
    // G.pay, G.base_stock, G.base_at and E.get_component were set before the port: the faked functions are resolved
    gf_test_shim::set_addr(gf::world::getComponent::kStableId, 0x1003);
    gf_test_shim::set_addr(gf::stations::baseAtPosition::kStableId, 0x1004);
    gf_test_shim::set_addr(gf::stations::baseStockForPlayer::kStableId, 0x1005);
    gf_test_shim::set_addr(gf::gems::payMaterial::kStableId, 0x1006);
    auto sync_gems_gf = [&] {
        auto get = [&](const char* k) -> uintptr_t { auto it = symbols.find(k); return it == symbols.end() ? 0 : it->second; };
        gf_test_shim::set_addr(gf::gems::payLines::kStableId, get("gems/PayLines"));
        gf_test_shim::set_tap_addr(gf::gems::gemAction::kStableId, gf::gems::gemAction::tap_paySlot::kTapIndex, get("gems/PaySlot"));
        gf_test_shim::set_addr(gf::rules::inventoryPay::kStableId, get("rules/InventoryPay"));
        gf_test_shim::set_addr(gf::ui::gemForgeActions::kStableId, get("ui/GemForgeActions"));
        gf_test_shim::set_tap_addr(gf::ui::gemForgeActions::kStableId, gf::ui::gemForgeActions::tap_affordSlot::kTapIndex, get("ui/GemForgeAffordSlot"));
        gf_test_shim::set_tap_addr(gf::ui::gemForgeActions::kStableId, gf::ui::gemForgeActions::tap_affordUpgrade::kTapIndex, get("ui/GemForgeAffordUpgrade"));
        gf_test_shim::set_addr(gf::stations::clientUiAvailableCount::kStableId, get("stations/client.UiAvailableCount"));
    };
    auto resolve_gems = [&] { sync_gems_gf(); gems_sources_resolve(); };
    gf_test_shim::state().on_subscribe = [&](uint32_t func_id, uint32_t phase, const char*) -> KilnResult {
        if (phase == KILN_GF_PHASE_BEFORE) {
            KilnGameFuncInfo fi{}; fi.size = sizeof fi;
            if (gf_test_shim::api()->info(func_id, &fi) == KILN_OK && fi.address) ++raw_links[fi.address];
        }
        return KILN_OK;
    };
    KilnWorldApi world{}; world.position = &position; g_w = &world;
    G.craft_ok = G.registered_ok = G.read = true;
    H_FACTORY = 99;
    G.recipe_paid = 0x5555;
    seed_station_layout(G);
    uint8_t infos[0xa0 * 2] = {};
    wr(infos, 0, uint32_t{1});
    infos[0x9d] = 2;  // CanAccessInventories
    uint8_t bases[0x400] = {};
    wr(bases, 0x10, infos);
    g_srv_bases.store(bases);
    fixture::bases = bases;
    G.bases_count = 0; G.stride = 0x100;
    G.stock_items = 0x20; G.stock_items_count = 0x28; G.stock_water = 0x30; G.stock_water_count = 0x38;

    alignas(16) uint8_t code[0x300] = {};
    auto put_call = [&](size_t at, uintptr_t target) -> uintptr_t {
        code[at] = 0xE8;
        const auto rel = static_cast<int32_t>(target - (reinterpret_cast<uintptr_t>(code) + at + 5));
        std::memcpy(code + at + 1, &rel, 4);
        return reinterpret_cast<uintptr_t>(code + at + 5);
    };
    const uintptr_t inv_pay = reinterpret_cast<uintptr_t>(code + 0x200);
    const uintptr_t avail_fn = reinterpret_cast<uintptr_t>(code + 0x240);
    const uintptr_t pay_lines = reinterpret_cast<uintptr_t>(code + 0x10);
    const uintptr_t pay_slot_ret = put_call(0x10 + 0x8c, inv_pay);
    const uintptr_t pay_slot = pay_slot_ret - 5;
    const uintptr_t actions = reinterpret_cast<uintptr_t>(code + 0x100);
    const uintptr_t afford_slot = put_call(0x130, avail_fn);
    const uintptr_t afford_upg = put_call(0x160, avail_fn);

    symbols = {
        {"gems/PayLines", pay_lines}, {"gems/PaySlot", pay_slot}, {"rules/InventoryPay", inv_pay},
        {"ui/GemForgeActions", actions}, {"ui/GemForgeAffordSlot", afford_slot},
        {"ui/GemForgeAffordUpgrade", afford_upg}, {"stations/client.UiAvailableCount", avail_fn},
    };

    // ---- 1. Resolve on server & client ----
    side_now = KILN_SIDE_SERVER;
    resolve_gems();
    CHECK(g_gems_feat && g_gems.pay_lines == pay_lines && g_gems.pay_slot == pay_slot && lowered.empty());

    // Wrong call target lowers crafting.gem_sources
    symbols["rules/InventoryPay"] = inv_pay + 4;
    resolve_gems();
    CHECK(!g_gems_feat && lowered["crafting.gem_sources"] == KILN_CAP_REASON_SYMBOL_MISSING);
    symbols["rules/InventoryPay"] = inv_pay; lowered.clear();

    // Client resolve also checks GemForgeAffordSlot & Upgrade -> UiAvailableCount
    side_now = KILN_SIDE_CLIENT;
    resolve_gems();
    CHECK(g_gems_feat && lowered.empty());
    symbols["ui/GemForgeAffordUpgrade"] = actions + 0x10;
    resolve_gems();
    CHECK(!g_gems_feat && lowered["crafting.gem_sources"] == KILN_CAP_REASON_SYMBOL_MISSING);
    symbols["ui/GemForgeAffordUpgrade"] = afford_upg; lowered.clear();
    side_now = KILN_SIDE_SERVER;
    resolve_gems();
    CHECK(g_gems_feat);

    // ---- 2. Registration + source_stock(KILN_CRAFT_SOURCE_STOCK_GEMS) ----
    constexpr uint32_t PLAYER = 1, CHEST = 2001, LINK = 2002, CRAFT_ONLY = 2003, FILTERED = 2004;
    constexpr uint32_t ESSENCE = 0x2b0cf1d5, OTHER = 0x11112222;
    auto add = [&](uint32_t container, uint32_t flags, uint32_t filter = 0, std::vector<KilnItemId> items = {}) {
        KilnCraftSourceRequest r{sizeof r, PLAYER, container, 0, filter, static_cast<uint32_t>(items.size()), items.data(), flags, 0};
        uint64_t h = 0;
        return t_add_source(10, &r, &h) == KILN_OK ? h : 0;
    };
    fixture::inventory = {
        {PLAYER, {{ESSENCE, 2}}},
        {CHEST, {{ESSENCE, 3}}},
        {LINK, {{ESSENCE, 20}, {OTHER, 4}}},
        {CRAFT_ONLY, {{ESSENCE, 50}}},
        {FILTERED, {{ESSENCE, 99}}},
    };
    // Next unknown flag bit (64) is refused
    { KilnCraftSourceRequest bad{sizeof bad, PLAYER, LINK, 0, 0, 0, nullptr, 64, 0}; uint64_t h = 0;
      CHECK(t_add_source(10, &bad, &h) == KILN_ERR_INVALID_ARGUMENT && !h); }
    const uint64_t craft_only = add(CRAFT_ONLY, 0);
    const uint64_t link = add(LINK, KILN_CRAFT_SOURCE_GEMS);
    const uint64_t filtered = add(FILTERED, KILN_CRAFT_SOURCE_GEMS, 1, {OTHER});  // allow OTHER only -> refuses ESSENCE
    CHECK(craft_only && link && filtered && g_registered.any_gems());

    KilnStationStack rows[4] = {}; uint32_t n = 0;
    // Outside any base (wilds forge): all Gems-opted links counted (filtered link excludes ESSENCE, craft-only excluded)
    fixture::in_base = false;
    CHECK(t_source_stock(PLAYER, KILN_CRAFT_SOURCE_STOCK_GEMS, rows, 4, &n) == KILN_OK && n == 2);
    CHECK(rows[0].item == OTHER && rows[0].count == 4 && rows[1].item == ESSENCE && rows[1].count == 20);
    CHECK(t_source_stock(PLAYER, uint32_t{KILN_CRAFT_SOURCE_STOCK_GEMS} | KILN_CRAFT_SOURCE_STOCK_RESPEC, rows, 4, &n) == KILN_ERR_INVALID_ARGUMENT);
    // Inside a base where LINK is a Magic chest: excluded from link extras (base counts it)
    fixture::in_base = true; uint32_t base_chest = LINK;
    wr(bases, 0, uint32_t{1}); wr(bases, 0x20, &base_chest); wr(bases, 0x28, uint64_t{1});
    CHECK(t_source_stock(PLAYER, KILN_CRAFT_SOURCE_STOCK_GEMS, rows, 4, &n) == KILN_OK && n == 0);
    wr(bases, 0, uint32_t{0}); fixture::in_base = false;

    // ---- 3. gems_server_pre: installs RawHook on gems/PayLines on demand ----
    gems_server_pre();
    CHECK(g_gems_ready.load() && g_gems_hooked.load() && raw_links[pay_lines] == 1);

    // ---- 4. Payment at a wilds forge (outside any base, stock_error=0x1f, base=-1) ----
    uint8_t tx[0x100] = {}; wr(tx, 0x70, bases); tx[0xb1] = 2;
    fixture::expected_tx = tx;
    uint8_t line[24] = {}; wr(line, 0x10, ESSENCE);
    struct { const uint8_t* ptr; uint64_t n; } costs{line, 1};
    auto pay_forge = [&](uint32_t cost, uintptr_t ret, bool scoped_tx = false) -> std::pair<int, uint32_t> {
        wr(line, 0x14, cost);
        fixture::paid.clear(); fixture::calls.clear(); fixture::wrong_tx = false;
        uint32_t code_out = 99;
        void* prev = t_gems_pay_tx;
        if (scoped_tx) t_gems_pay_tx = tx;
        const int r = craft_pay_impl(tx, &costs, PLAYER, 1, nullptr, ret, &code_out);
        t_gems_pay_tx = prev;
        return {r, code_out};
    };
    fixture::in_base = false; fixture::stock_error = 0x1f; fixture::stock_list.clear();
    auto [handled, rc] = pay_forge(10, pay_slot_ret);
    CHECK(handled == 1 && rc == 0 && !fixture::wrong_tx);
    CHECK(fixture::paid == std::vector<uint32_t>({PLAYER, LINK}));  // bag (2) then Gems link (8), craft-only untouched
    CHECK(fixture::inventory[PLAYER][ESSENCE] == 0 && fixture::inventory[LINK][ESSENCE] == 12 &&
          fixture::inventory[CRAFT_ONLY][ESSENCE] == 50 && fixture::inventory[FILTERED][ESSENCE] == 99);

    // ---- 5. Trampoline-safe scoping: ret is trampoline (not pay_slot_ret), t_gems_pay_tx == tx ----
    std::tie(handled, rc) = pay_forge(5, 0xdeadbeefULL, true);
    CHECK(handled == 1 && rc == 0 && fixture::inventory[LINK][ESSENCE] == 7);

    // ---- 6. Explicit GemPayer coexistence: gems_in_routed_pay() == true leaves payment completely to gems.payers ----
    fixture::routed_pay = true;
    std::tie(handled, rc) = pay_forge(5, pay_slot_ret, true);
    CHECK(handled == 0 && fixture::paid.empty() && fixture::inventory[LINK][ESSENCE] == 7);
    fixture::routed_pay = false;

    // ---- 7. Inside a base: bag -> base Magic chest -> Gems link ----
    fixture::inventory[PLAYER][ESSENCE] = 1;
    fixture::inventory[CHEST][ESSENCE] = 3;
    fixture::in_base = true; fixture::stock_error = 0; fixture::stock_list = {CHEST};
    std::tie(handled, rc) = pay_forge(6, pay_slot_ret, true);
    CHECK(handled == 1 && rc == 0 && fixture::paid == std::vector<uint32_t>({PLAYER, CHEST, LINK}));
    CHECK(fixture::inventory[PLAYER][ESSENCE] == 0 && fixture::inventory[CHEST][ESSENCE] == 0 && fixture::inventory[LINK][ESSENCE] == 5);

    // ---- 8. Shortfall: takes nothing (all-or-nothing) ----
    std::tie(handled, rc) = pay_forge(50, pay_slot_ret, true);
    CHECK(handled == 0 && fixture::paid.empty() && fixture::inventory[LINK][ESSENCE] == 5);

    // ---- 9. Client set_gem_stock forwards to kiln.ui.values + raises AvailableListRet (essence row) ----
    CHECK(t_set_gem_stock(2, nullptr, 0) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(t_set_gem_stock(1, nullptr, 1) == KILN_ERR_INVALID_ARGUMENT);
    { const KilnStationStack bad[] = {{0, 5}}; CHECK(t_set_gem_stock(1, bad, 1) == KILN_ERR_INVALID_ARGUMENT); }
    const KilnStationStack snap[] = {{ESSENCE, 25}};
    CHECK(t_set_gem_stock(1, snap, 1) == KILN_OK && g_gem_on.load());
    CHECK(fixture::uv_calls.size() == 1 && fixture::uv_calls[0].on == 1 &&
          fixture::uv_calls[0].rows.size() == 1 && fixture::uv_calls[0].rows[0].first == ESSENCE &&
          fixture::uv_calls[0].rows[0].second == 25);

    // hk_avail on AvailableListRet adds linked essence; AvailableRowRet1 stays unchanged
    g_avail_fn = avail_fn;
    g_avail_sites.list = 0x7001; g_avail_sites.row1 = 0x7002;
    auto sub_avail = gf::stations::clientUiAvailableCount::after(g_owner, &hk_avail, 0, 0, "test");
    auto call_avail = [&](uint32_t item) { return gf::stations::clientUiAvailableCount::invoke_for_test(item, nullptr, nullptr, fake_caller_ret).value; };
    fake_avail_game = 3; fake_caller_ret = 0x7001;
    CHECK(call_avail(ESSENCE) == 28);
    CHECK(call_avail(OTHER) == 3);
    fake_caller_ret = 0x7002;
    CHECK(call_avail(ESSENCE) == 3);
    CHECK(t_set_gem_stock(0, nullptr, 0) == KILN_OK && !g_gem_on.load());
    fake_caller_ret = 0x7001;
    CHECK(call_avail(ESSENCE) == 3);

    // Trailing count-0 row for duplicate item clears rather than keeping earlier count
    {
        const KilnStationStack dup_zero[] = {{ESSENCE, 25}, {ESSENCE, 0}};
        CHECK(t_set_gem_stock(1, dup_zero, 2) == KILN_OK && !g_gem_on.load());
    }

    // Active g_gem_on takes precedence over stale g_craft_on on AvailableListRet and shields other sites
    CHECK(t_set_gem_stock(1, snap, 1) == KILN_OK && g_gem_on.load());
    {
        std::lock_guard lk(g_craft_mu);
        g_craft_have[ESSENCE] = 99;
        g_craft_have[OTHER] = 50;
        g_craft_on.store(true);
    }
    fake_caller_ret = 0x7001;
    CHECK(call_avail(ESSENCE) == 28 && call_avail(OTHER) == 3);
    fake_caller_ret = 0x7002;
    CHECK(call_avail(ESSENCE) == 3);
    {
        std::lock_guard lk(g_craft_mu);
        g_craft_have.clear();
        g_craft_on.store(false);
    }
    CHECK(t_set_gem_stock(0, nullptr, 0) == KILN_OK && !g_gem_on.load());

    // If kiln.ui.values refuses linked hooks, set_gem_stock returns the error, disables g_gem_on, and warns once
    logs.clear();
    fixture::uv_result = KILN_ERR_UNAVAILABLE;
    CHECK(t_set_gem_stock(1, snap, 1) == KILN_ERR_UNAVAILABLE && !g_gem_on.load());
    fake_caller_ret = 0x7001;
    CHECK(call_avail(ESSENCE) == 3);
    CHECK(t_set_gem_stock(1, snap, 1) == KILN_ERR_UNAVAILABLE && !g_gem_on.load());
    {
        int warns = 0;
        for (const auto& l : logs)
            if (l.find("could not be installed") != std::string::npos) ++warns;
        CHECK(warns == 1);
    }
    fixture::uv_result = KILN_OK;

    // ---- 10. Stand-down on foreign code over gems/PayLines ----
    g_gems_ready.store(false); g_gems_hooked.store(false); g_gems_off.store(false);
    foreign = {pay_lines + 0x10};
    gems_server_pre();
    CHECK(g_gems_off.load() && !g_gems_ready.load() && lowered["crafting.gem_sources"] == KILN_CAP_REASON_FAULTED);

    // ---- 11. World teardown clears client gem stock and notifies ui.values ----
    CHECK(t_set_gem_stock(1, snap, 1) == KILN_OK && g_gem_on.load());
    const size_t before_close_uv = fixture::uv_calls.size();
    stations_world_closed();
    CHECK(!g_gem_on.load() && fixture::uv_calls.size() == before_close_uv + 1 && fixture::uv_calls.back().on == 0);

    std::printf("gem_sources_test: %d passed, %d failed\n", pass, fail);
    return fail ? 1 : 0;
}
