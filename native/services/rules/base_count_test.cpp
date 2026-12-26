// SPDX-License-Identifier: MIT
// kiln.rules.base_count on the host (no game, no Windows binary): the real stages over a fake kiln.world that steps a fake
// home_base_count_reset + home_base_count, the room under the game's base structures, the checks that turn it off.
#include "base_count.cpp"
#include "fake_gf.h"

#include <algorithm>
#include <map>
#include <vector>

namespace {
using namespace kiln_rules_base_count;

int failures = 0;
void check(bool ok, const std::string& why) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", why.c_str());
    failures += !ok;
}

// ---- the fake game ----
constexpr uint32_t kAbandoned = 0x28, kCount = 0x1c, kHighest = 0x20, kLevel = 0x14;
struct Base {
    uint8_t b[0x30]{};
};
struct Sps {
    uint8_t b[0x30]{};
    uint32_t& count() { return *reinterpret_cast<uint32_t*>(b + kCount); }
    uint32_t& level() { return *reinterpret_cast<uint32_t*>(b + kLevel); }
};
Sps sps;
uint8_t balancing[8];
uint32_t table[8] = {1, 3, 6, 10, 15, 16, 20, 20};  // the altars at each Flame level (6, 7: a mod past the game's 16)
uint32_t __fastcall fake_limit(void* bal, uint32_t level) {
    if (bal != balancing) return 1;
    return std::min<uint32_t>(table[level < 8 ? level : 7], 255);
}
std::vector<KilnEntity> ids;
std::vector<Base> bases;

// ---- the fake core ----
std::map<std::string, uintptr_t> symbols;
std::map<std::string, int64_t> constants;
std::string feature_off;
bool tick_thread = true;
std::vector<std::string> logs;
const void* published = nullptr;
KilnWorldEventFn world_fn = nullptr;
KilnTickFn pre_fn = nullptr, post_fn = nullptr;

bool KILN_CALL f_feature(KilnStr n) { return std::string(n.ptr, n.len) != feature_off; }
KilnResult KILN_CALL f_symbol(KilnStr n, uintptr_t* out) {
    const auto it = symbols.find(std::string(n.ptr, n.len));
    *out = it == symbols.end() ? 0 : it->second;
    return it == symbols.end() ? KILN_ERR_NOT_FOUND : KILN_OK;
}
KilnResult KILN_CALL f_constant(KilnStr n, int64_t* out) {
    const auto it = constants.find(std::string(n.ptr, n.len));
    if (it == constants.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}
void KILN_CALL f_log(KilnOwner, int32_t, KilnStr t) { logs.emplace_back(t.ptr, t.len); }
bool KILN_CALL f_tick() { return tick_thread; }
uintptr_t KILN_CALL f_server_world() { return 0x5000; }
uintptr_t KILN_CALL f_singleton(uintptr_t, KilnStr n) {
    const std::string s(n.ptr, n.len);
    if (s == "ServerProgressSystem") return reinterpret_cast<uintptr_t>(&sps);
    if (s == "BalancingRegistry") return reinterpret_cast<uintptr_t>(balancing);
    return 0;
}
KilnResult KILN_CALL f_sub_world(KilnOwner, KilnWorldEventFn fn, void*, KilnHandle* h) {
    world_fn = fn;
    *h = 1;
    return KILN_OK;
}
KilnResult KILN_CALL f_sub_tick(KilnOwner, int32_t kind, KilnTickFn fn, void*, KilnHandle* h) {
    (kind == KILN_TICK_PRE ? pre_fn : post_fn) = fn;
    *h = 2;
    return KILN_OK;
}
KilnResult KILN_CALL f_register(KilnOwner, KilnStr, const void* t) {
    published = t;
    return KILN_OK;
}

// ---- the fake kiln.world ----
bool directory = true;
uint64_t count_update = 0x1000, reset_update = 0x2000;
const char* tpl_name = "BaseIdComponent";
bool progress_program = true;  // the directory has server_progress
KilnResult progress_wrap_rc = KILN_OK;
struct Stage {
    int32_t program;
    int32_t stage;
    KilnWrapStageFn fn;
    uint32_t state = KILN_WRAP_PENDING;
};
std::vector<Stage> stages;
KilnResult wrap_rc = KILN_OK;

int32_t KILN_CALL w_find(uint32_t, KilnStr n) {
    if (!directory) return -1;
    const std::string s(n.ptr, n.len);
    if (s == "server_progress") return progress_program ? 9 : -1;
    return s == "home_base_count_reset" ? 7 : s == "home_base_count" ? 8 : -1;
}
KilnResult KILN_CALL w_info(uint32_t, int32_t index, KilnGameProgramInfo* out) {
    out->index = index;
    out->update_rva = index == 8 ? count_update : index == 9 ? 0x3000 : reset_update;
    out->flags = KILN_GAME_PROGRAM_GAME;
    return KILN_OK;
}
int32_t KILN_CALL w_list(uint32_t, int32_t index, int32_t list, KilnStr* names, uint32_t cap) {
    if (index == 9 && cap >= 2) {
        if (list == KILN_GAME_LIST_READ) return names[0] = ks("Level"), names[1] = ks("DynamicServerProgress"), 2;
        if (list == KILN_GAME_LIST_SYS_WRITE) return names[0] = ks("ecs::ServerProgressSystem"), 1;
        return 0;
    }
    if (index != 8 || cap < 2) return -1;
    if (list == KILN_GAME_LIST_TPL) return names[0] = ks(tpl_name), 1;
    if (list == KILN_GAME_LIST_READ) return names[0] = ks("Level"), 1;
    if (list == KILN_GAME_LIST_SYS_READ) return names[0] = ks("BalancingRegistry"), names[1] = ks("impact::AttributeRegistry"), 2;
    if (list == KILN_GAME_LIST_SYS_WRITE) return names[0] = ks("keen::ecs::ServerProgressSystem"), 1;
    return 0;
}
KilnResult KILN_CALL w_wrap(KilnOwner, uint32_t, int32_t index, int32_t stage, int32_t, KilnWrapStageFn fn, void*, KilnHandle* out) {
    if (index != 8 && index != 9) return KILN_ERR_NOT_FOUND;
    if (index == 9 && progress_wrap_rc != KILN_OK) return progress_wrap_rc;
    if (wrap_rc != KILN_OK) return wrap_rc;
    stages.push_back({index, stage, fn});
    *out = stages.size();
    return KILN_OK;
}
KilnResult KILN_CALL w_unwrap(KilnHandle) { return KILN_OK; }
KilnResult KILN_CALL w_wrap_info(KilnHandle h, KilnGameWrapInfo* out) {
    if (!h || h > stages.size()) return KILN_ERR_NOT_FOUND;
    out->state = stages[h - 1].state;
    return KILN_OK;
}
struct SliceRange {
    size_t first, end;
};
KilnResult KILN_CALL w_iterate(KilnGameSlice* s, KilnSliceEntityFn each, void* user) {
    if (s->program_index == 9) {  // server_progress: the progress entity
        uint64_t iter = 0;
        each(&iter, 0, 5, user);
        return KILN_OK;
    }
    const auto* r = static_cast<const SliceRange*>(s->internal);
    for (size_t i = r->first; i < r->end; ++i) {
        uint64_t iter = i;
        if (each(&iter, static_cast<uint32_t>(i - r->first), ids[i], user)) break;
    }
    return KILN_OK;
}
void* KILN_CALL w_slot(KilnGameSlice*, const uint64_t* iter, int32_t list, int32_t i, uint32_t* size, uint8_t* writable) {
    *writable = 0;
    *size = 0;
    if (list == KILN_GAME_LIST_TPL && i == 0) return *size = sizeof(Base), bases[*iter].b;
    if (list == KILN_GAME_LIST_SYS_READ && i == 0) return balancing;
    if (list == KILN_GAME_LIST_SYS_WRITE && i == 0) return sps.b;
    return nullptr;
}

KilnApi api{};
KilnWorldApi world{};
bool world_loaded = true;
kiln_rules_test::GfHost g_gf;
kiln::gate::functions::ScopedFake g_fake_limit;

const void* KILN_CALL f_service(KilnStr n, uint32_t) {
    const std::string_view s(n.ptr, n.len);
    if (s == KILN_WORLD_SERVICE) return world_loaded ? &world : nullptr;
    if (s == KILN_GATE_FUNCTIONS_SERVICE) return g_gf.table();
    return nullptr;
}

void sync_gf() {
    g_fake_limit.reset();
    g_gf.symbols = symbols;
    g_gf.rebuild();
    g_fake_limit = kiln::gate::functions::limits::altarLimit::set_fake(&fake_limit);
}

void reset_fake() {
    symbols = {{"rules/BaseCount", 0x1000}, {"rules/BaseCountReset", 0x2000},
               {"rules/BaseLimitFn", reinterpret_cast<uintptr_t>(&fake_limit)},
               {"limits/AltarLimit", reinterpret_cast<uintptr_t>(&fake_limit)}};
    constants = {{"rules/basecount.abandoned", kAbandoned}, {"rules/basecount.count", kCount},
                 {"rules/basecount.highest", kHighest}, {"rules/basecount.level", kLevel}, {"rules/basecount.slots", 16}};
    feature_off.clear();
    world_loaded = true;
    world_fn = nullptr;
    pre_fn = post_fn = nullptr;
    tick_thread = directory = true;
    count_update = 0x1000;
    reset_update = 0x2000;
    tpl_name = "BaseIdComponent";
    stages.clear();
    wrap_rc = KILN_OK;
    progress_program = true;
    progress_wrap_rc = KILN_OK;
    table[3] = 10;
    published = nullptr;
    sps = Sps{};
    sps.level() = 3;  // limit 10
    // the service's own state, as a fresh process has it
    L = Layout{};
    g_off.clear();
    g_ready = false;
    g_detail.clear();
    g_index = w_base = w_bal = w_sps = -1;
    g_before = g_after = g_progress = 0;
    p_sps = -1;
    g_guarded.store(0);
    g_bal.store(nullptr);
    g_step_left.store(0);
    g_step_after.store(-1);
    g_recounted.store(0);
    g_want = false;
    publish_named(nullptr, 0);
    g_step.store(~0ull);
    g_last_counted.store(-1);
    g_last_left.store(0);
    g_steps.store(0);
    g_skipped.store(0);
    g_broken.store(0);
    api.size = sizeof api;
    api.feature = &f_feature;
    api.symbol = &f_symbol;
    api.constant = &f_constant;
    api.log = &f_log;
    api.on_tick_thread = &f_tick;
    api.server_world = &f_server_world;
    api.singleton = &f_singleton;
    api.subscribe_world = &f_sub_world;
    api.subscribe_tick = &f_sub_tick;
    api.register_service = &f_register;
    api.service = &f_service;
    world.header = {sizeof world, 4};
    world.game_program_find = &w_find;
    world.game_program_info = &w_info;
    world.game_program_list = &w_list;
    world.game_program_wrap = &w_wrap;
    world.game_program_unwrap = &w_unwrap;
    world.game_wrap_info = &w_wrap_info;
    world.game_slice_iterate = &w_iterate;
    world.game_slice_slot = &w_slot;
    sync_gf();
}

// The world: `n` altars (ids 600..), every `abandoned` one abandoned.
void altars(size_t n, std::vector<size_t> abandoned = {}) {
    ids.clear();
    bases.assign(n, Base{});
    for (size_t i = 0; i < n; ++i) ids.push_back(static_cast<KilnEntity>(600 + i));
    for (size_t i : abandoned) bases[i].b[kAbandoned] = 1;
}

const KilnBaseCountApi* table_of() { return static_cast<const KilnBaseCountApi*>(published); }

// One server step: the reset (unless `no_reset`), then home_base_count over `split` slices with Kiln's stages around each.
void step(uint64_t n, bool no_reset = false, size_t split = 1) {
    for (auto& s : stages)  // kiln.world applies them in the Pre
        if (s.state == KILN_WRAP_PENDING) s.state = KILN_WRAP_ACTIVE;
    if (pre_fn) pre_fn(nullptr, nullptr);
    if (!no_reset) sps.count() = 0;
    const size_t per = (ids.size() + split - 1) / std::max<size_t>(split, 1);
    for (size_t first = 0; first < ids.size(); first += per) {
        SliceRange r{first, std::min(ids.size(), first + per)};
        KilnGameSlice s{};
        s.size = sizeof s;
        s.world_kind = KILN_WORLD_SERVER;
        s.count = static_cast<uint32_t>(r.end - r.first);
        s.step = n;
        s.program_index = 8;
        s.internal = &r;
        for (auto& st : stages)
            if (st.program == 8 && st.stage == KILN_WRAP_BEFORE) st.fn(&s, nullptr);
        for (size_t i = r.first; i < r.end; ++i)  // the game's update
            if (bases[i].b[kAbandoned] == 0) ++sps.count();
        for (auto& st : stages)
            if (st.program == 8 && st.stage == KILN_WRAP_AFTER) st.fn(&s, nullptr);
    }
}

// server_progress in step `n`: it writes the world's Flame level (here: to `level`), then Kiln's After stages run.
void progress(uint64_t n, uint32_t level) {
    sps.level() = level;
    KilnGameSlice s{};
    s.size = sizeof s;
    s.world_kind = KILN_WORLD_SERVER;
    s.count = 1;
    s.step = n;
    s.program_index = 9;
    for (auto& st : stages)
        if (st.program == 9 && st.stage == KILN_WRAP_AFTER && st.state == KILN_WRAP_ACTIVE) st.fn(&s, nullptr);
}

// The placement check: a new altar only while count + reservations < the limit at the world's level.
bool may_place(uint32_t reservations = 0) { return sps.count() + reservations < fake_limit(balancing, sps.level()); }

KilnBaseCountState state() {
    KilnBaseCountState s{};
    s.size = sizeof s;
    table_of()->state(&s);
    return s;
}

void test_room_and_steps() {
    reset_fake();
    altars(5);
    check(publish(&api, 1) == KILN_OK && table_of(), "the table is published");
    sps.level() = 3;  // limit 10: room 6 under the game's 16
    auto s = state();
    check(s.state == KILN_BASE_COUNT_IDLE && s.limit == 10 && s.hard == 16 && s.room == 6 && s.named == 0,
          "idle: limit 10, 16 base structures, room 6, no stage made");
    check(stages.empty(), "no stage is made before an altar is named");
    step(1);
    check(sps.count() == 5, "without named altars the game's count stands");
    const KilnEntity two[] = {601, 603};
    check(table_of()->set(two, 2) == KILN_OK && stages.size() == 3, "naming altars makes the Before and After stages and the level guard");
    check(state().state == KILN_BASE_COUNT_PENDING, "pending until kiln.world applies them");
    step(2);
    check(sps.count() == 3, "two named altars come off the count (5 -> 3)");
    step(3);
    check(sps.count() == 3, "every step again: no build-up across steps");
    s = state();
    check(s.state == KILN_BASE_COUNT_ACTIVE && s.counted == 5 && s.left_out == 2 && s.steps >= 1,
          "state: the game counted 5, 2 left out");
    // two slices in one step share the room
    sps.level() = 4;  // limit 15: room 1
    step(4, false, 2);
    check(sps.count() == 4, "limit 15: room for one only, across two slices (5 -> 4)");
    sps.level() = 5;  // limit 16: no room
    step(5);
    check(sps.count() == 5, "limit at the game's 16: nothing is left out");
    sps.level() = 6;  // limit 20: a mod past the 16
    step(6);
    check(sps.count() == 5 && state().room == 0, "a limit past the 16: room 0, nothing is left out");
    // an abandoned altar is not counted by the game: not taken off either
    sps.level() = 3;
    altars(5, {1});
    step(7);
    check(sps.count() == 3, "abandoned 601 is not counted by the game, 603 is left out (4 -> 3)");
    // the count was not reset in this step: left alone
    altars(5);
    const uint64_t skipped = state().skipped;
    sps.count() = 5;
    step(8, true);
    check(sps.count() == 10 && state().skipped == skipped + 1, "a step whose count was not reset is left alone");
    step(9);
    check(sps.count() == 3, "the next reset step works again");
    // a set naming no altar of the world, and the cleared set
    const KilnEntity other[] = {900};
    table_of()->set(other, 1);
    step(10);
    check(sps.count() == 5, "an entity that is no altar of the slice changes nothing");
    table_of()->set(nullptr, 0);
    step(11);
    check(sps.count() == 5 && state().named == 0, "the cleared set leaves the count alone");
    // the world stops: the set goes
    table_of()->set(two, 2);
    KilnWorldEvent e{sizeof e, KILN_WORLD_STOPPING, KILN_WORLD_SERVER, 1, 0x5000};
    world_fn(&e, nullptr);
    check(state().named == 0, "a stopping server world clears the set");
}

void test_arguments() {
    reset_fake();
    altars(2);
    publish(&api, 1);
    std::vector<KilnEntity> many(KILN_BASE_COUNT_MAX + 1, 600);
    check(table_of()->set(many.data(), static_cast<uint32_t>(many.size())) == KILN_ERR_INVALID_ARGUMENT, "more than 64 refused");
    check(table_of()->set(nullptr, 2) == KILN_ERR_INVALID_ARGUMENT, "a null list with a count refused");
    tick_thread = false;
    const KilnEntity one[] = {600};
    check(table_of()->set(one, 1) == KILN_ERR_WRONG_THREAD, "set off the tick thread refused");
    KilnBaseCountState s{};
    s.size = sizeof s;
    check(table_of()->state(&s) == KILN_ERR_WRONG_THREAD, "state off the tick thread refused");
    tick_thread = true;
    s.size = 8;
    check(table_of()->state(&s) == KILN_ERR_INVALID_ARGUMENT, "a short state struct refused");
    // the world's directory is not read yet: pending, made in a later Pre
    directory = false;
    check(table_of()->set(one, 1) == KILN_OK && stages.empty() && state().state == KILN_BASE_COUNT_PENDING,
          "before the server world's programs are read: pending, no stage");
    directory = true;
    step(1);
    step(2);
    check(stages.size() == 3 && sps.count() == 1, "a later Pre makes the stages; once applied the altar is left out (2 -> 1)");
}

// The room is the step's; the limit may rise before the next recount. Whatever the order of server_progress, the checks
// and home_base_count, a check never sees a count that lets the world pass the game's 16 base structures.
void test_limit_rises() {
    reset_fake();
    altars(16);  // 16 altars: the most the game holds
    publish(&api, 1);
    std::vector<KilnEntity> named(ids.begin(), ids.begin() + 6);
    table_of()->set(named.data(), 6);
    sps.level() = 3;  // limit 10: room 6
    step(1);
    step(2);
    check(sps.count() == 10 && !may_place(), "level 3: 16 altars, 6 left out, count 10 at the limit 10: no placement");
    // the Flame level rises to 4 (limit 15, room 1) in server_progress after home_base_count, before the checks
    progress(2, 4);
    check(sps.count() == 15 && !may_place(), "the level rises after the count: the 5 past the new room count again at once (15)");
    step(3);
    check(sps.count() == 15, "the next step counts with the new room");
    // a mod raises the limit between steps (the tick thread): the next Pre counts them again before any check
    sps.level() = 3;
    step(4);
    check(sps.count() == 10, "back at level 3: 6 left out");
    table[3] = 14;  // a mod's limit at level 3 (room 2)
    if (pre_fn) pre_fn(nullptr, nullptr);
    check(sps.count() == 14 && !may_place(), "a limit raised between steps: the Pre counts 4 again (14)");
    table[3] = 10;
    step(5);
    sps.level() = 5;  // limit 16, set where Kiln has no stage (Post sees it)
    if (post_fn) post_fn(nullptr, nullptr);
    check(sps.count() == 16 && !may_place(), "a limit at 16 seen in the Post: every altar counts again (16)");
    // a count the game made again since is not Kiln's: left alone
    sps.level() = 3;
    step(6);
    sps.count() = 0;  // home_base_count_reset ran
    progress(6, 4);
    check(sps.count() == 0, "after the game's reset the guard does not touch the count");
    // the guard's stage is refused or disabled: nothing is left out
    reset_fake();
    altars(16);
    progress_wrap_rc = KILN_ERR_UNAVAILABLE;
    publish(&api, 1);
    check(table_of()->set(named.data(), 6) == KILN_ERR_UNAVAILABLE && state().state == KILN_BASE_COUNT_OFF,
          "no stage on server_progress: off");
    step(1);
    check(sps.count() == 16, "no guard: the game's count stands");
    reset_fake();
    altars(16);
    publish(&api, 1);
    table_of()->set(named.data(), 6);
    step(1);
    for (auto& st : stages)
        if (st.program == 9) st.state = KILN_WRAP_REMOVED;
    step(2);
    step(3);
    check(sps.count() == 16 && state().state == KILN_BASE_COUNT_STOPPED, "the guard's stage stopped: nothing is left out, stopped");
    reset_fake();
    altars(16);
    progress_program = false;
    publish(&api, 1);
    check(table_of()->set(named.data(), 6) == KILN_OK && stages.empty(), "no server_progress (yet): pending, no stage");
    step(1);
    check(sps.count() == 16, "pending: the game's count stands");
}

void off_case(const char* why, void (*change)(), const char* text) {
    reset_fake();
    altars(2);
    change();
    sync_gf();
    publish(&api, 1);
    const KilnEntity one[] = {600};
    const KilnResult rc = table_of()->set(one, 1);
    const auto s = state();
    check(rc == KILN_ERR_UNAVAILABLE && s.state == KILN_BASE_COUNT_OFF && std::string(s.detail).find(text) != std::string::npos &&
              stages.empty(),
          std::string(why) + ": off with its reason (" + s.detail + ")");
    step(1);
    check(sps.count() == 2, std::string(why) + ": the game's count stands");
}

void test_off() {
    off_case("feature off", [] { feature_off = "rules.base_count"; }, "rules.base_count is off");
    off_case("no limit", [] { symbols.erase("limits/AltarLimit"); }, "not found");
    off_case("another limit function", [] { symbols["rules/BaseLimitFn"] = 0x3000; }, "another function");
    off_case("count misaligned", [] { constants["rules/basecount.count"] = 0x1d; }, "another layout");
    off_case("no slots", [] { constants.erase("rules/basecount.slots"); }, "another layout");
    off_case("count update elsewhere", [] { count_update = 0x1100; }, "other code");
    off_case("reset update elsewhere", [] { reset_update = 0x2100; }, "other code");
    off_case("no BaseIdComponent", [] { tpl_name = "Other"; }, "does not name");
    off_case("wraps off", [] { wrap_rc = KILN_ERR_UNAVAILABLE; }, "wraps are off");
    off_case("no wraps API", [] { world.header.size = 8; }, "no program wraps");
}

// kiln-rules.dll loads alphabetically before kiln-world.dll, so kiln.world is absent during kiln_plugin_main (publish)
// and only arrives before on_ready. Looking up kiln.world too early must not latch the service OFF for the process.
void test_world_loads_after_publish() {
    reset_fake();
    altars(12);
    world_loaded = false;
    publish(&api, 1);
    check(world_fn == nullptr && pre_fn == nullptr && post_fn == nullptr, "publish without kiln.world waits for ready()");
    world_loaded = true;
    ready();
    check(world_fn != nullptr && pre_fn != nullptr && post_fn != nullptr, "ready() subscribes once kiln.world is loaded");
    const auto s0 = state();
    check(s0.state == KILN_BASE_COUNT_IDLE && std::string(s0.detail).empty(),
          std::string("world loaded after publish: idle, not OFF (got state ") + std::to_string(s0.state) + ", " + s0.detail + ")");
    const KilnEntity two[] = {600, 601};
    check(table_of()->set(two, 2) == KILN_OK, "world loaded after publish: set succeeds");
    step(1);
    check(sps.count() == 10, "world loaded after publish: leaves 2 altars out on step 1");
    step(2);
    check(sps.count() == 10 && state().state == KILN_BASE_COUNT_ACTIVE && state().left_out == 2,
          "world loaded after publish: active with 2 altars left out");
    // When kiln.world is still absent at ready(), it cleanly reports OFF.
    reset_fake();
    world_loaded = false;
    publish(&api, 1);
    ready();
    const auto s1 = state();
    check(s1.state == KILN_BASE_COUNT_OFF && std::string(s1.detail).find("no program wraps") != std::string::npos,
          std::string("world still absent at ready(): OFF (") + s1.detail + ")");
}
}  // namespace

int main() {
    test_room_and_steps();
    test_arguments();
    test_limit_rises();
    test_off();
    test_world_loads_after_publish();
    std::printf("%s: %d failure(s)\n", failures ? "FAIL" : "PASS", failures);
    return failures ? 1 : 0;
}
