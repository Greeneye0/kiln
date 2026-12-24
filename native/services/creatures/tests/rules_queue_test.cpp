// SPDX-License-Identifier: MIT
// The real job queue, destruction observer, Pre transfer and ABI drain, with no game or Wine.
#include <algorithm>
#include <cassert>
#include <cstdarg>
#include <iostream>
#include <memory>
#include <thread>
#include "services/game_functions_core.h"
#include "../rules.cpp"

namespace {
bool test_exists[4] = {false, true, true, true};
bool test_lifecycle = true, test_symbol = true;
int warnings = 0, drops = 0;
int g_entry_installs = 0;
KilnWorldEventFn world_event = nullptr;
std::unique_ptr<kiln::gate::GameFunctionsCore> g_gf;

void reset_gf() {
    kcr::rules_lifetime_unload(nullptr);
    kiln::gate::functions::bind(nullptr);
    kiln::gate::GameFunctionsEnv env{};
    env.side = KILN_SIDE_SERVER;
    env.resolve_symbol = [](void*, std::string_view, uintptr_t* out) -> bool {
        if (!test_symbol) return false;
        *out = 0x2000;
        return true;
    };
    env.install_entry_hook = [](void*, uint32_t, uintptr_t, uint32_t, uint32_t, bool, KilnTypedFn, void*,
                                KilnHandle* out) -> KilnResult {
        *out = static_cast<KilnHandle>(++g_entry_installs);
        return KILN_OK;
    };
    g_gf = std::make_unique<kiln::gate::GameFunctionsCore>(env);
    kiln::gate::functions::bind(g_gf->table());
}

uint32_t sub_count(uint32_t stable_id) {
    KilnGameFuncInfo inf{};
    inf.size = sizeof inf;
    return g_gf && g_gf->info(stable_id, &inf) == KILN_OK ? inf.subscriber_count : 0u;
}

void destroyed(uint32_t e, uintptr_t storage = 0x1020) {
    auto rc = kiln::gate::functions::spawn::destroyEntity::invoke_for_test(reinterpret_cast<void*>(storage), e, 0, 0);
    assert(rc.ok());
}
void pre() { kcr::rules_pre_work(); }
}

int test_attack_picks();  // below main
int test_no_table_is_full();
thread_local uint32_t t_entity = 0;  // what a job thread's context stands for

namespace kcr {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
uint64_t g_step = 1;
Layout L;
Fns fn;
Features F;
ArsenalLayout AL;
void logf(int level, const char*, ...) {
    if (level == KILN_LOG_WARN) ++warnings;
    if (level == KILN_LOG_DEBUG) ++drops;
}
bool on_tick() { return true; }
uintptr_t world() { return 0x1000; }
bool entity_exists(KilnEntity e) { return e < 4 && test_exists[e]; }
void* component(KilnEntity, uint32_t, uint32_t*) { return nullptr; }
bool seh_read(const void*, void*, size_t) { return false; }
bool seh_write(void*, const void*, size_t) { return false; }
void (*g_on_current_entity)() = nullptr;  // review-owner-retire-p2: runs inside a job dispatch (ctx_entity)
bool seh_current_entity(void*, uint32_t* out) {
    if (g_on_current_entity) g_on_current_entity();
    return *out = t_entity, t_entity != 0;
}
RuleUses arsenal_uses() { return {}; }
bool arsenal_layout_ready() { return true; }
bool arsenal_writer_ready() { return true; }
uint32_t arsenal_count_kiln() { return 0; }
void arsenal_map_stats(uint32_t* capacity, uint32_t* count) { *capacity = *count = 0; }
void arsenal_release_owner(KilnOwner) {}
bool brains_switch_for(KilnEntity) { return true; }
void brains_stop_walker(KilnEntity) {}
KilnResult arsenal_record_of(KilnEntity, const uint8_t**) { return KILN_ERR_NOT_FOUND; }
}

namespace {
kcr::Handler& handler(uint32_t id) { return *kcr::g_handlers.at(kcr::rules_job_index(id)); }
}

int main() {
    using namespace kcr;
    KilnApi api{};
    api.size = sizeof api;
    api.feature = [](KilnStr) { return test_lifecycle; };
    api.constant = [](KilnStr, int64_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    api.service = [](KilnStr name, uint32_t) -> const void* {
        if (name.ptr && std::string_view(name.ptr, name.len) == KILN_GATE_FUNCTIONS_SERVICE && g_gf) return g_gf->table();
        return nullptr;
    };
    api.subscribe_world = [](KilnOwner, KilnWorldEventFn fn, void*, KilnHandle*) -> KilnResult {
        world_event = fn;
        return KILN_OK;
    };
    g_api = &api;
    L.world_storage = 0x20;
    reset_gf();
    rules_lifetime_init();
    assert(subs().life_destroy && sub_count(gf::spawn::destroyEntity::kStableId) == 1);
    pre();
    assert(g_life_storage == 0x1020 && world_event);
    KilnRuleWork out[2]{};

    // The job captures tokens before the Pre transfer. No exists=false gap, same ID and storage address.
    std::thread job([] { want(W_ACTION, 1, 10, 2); });
    job.join();
    auto original = g_want.front().life;
    assert(original && g_want.front().target_life);
    destroyed(1);
    want(W_ACTION, 1, 11, 2);
    assert(g_want.back().life != original);
    pre();
    assert(rules_drain_api(out, 1) == 1 && out[0].id == 11);  // skips stale work without ending the drain early
    assert(rules_drain_api(out, 1) == 0 && drops == 1);

    // Destruction between Pre and drain also invalidates work; the replacement has its own fresh token.
    want(W_ACTION, 1, 12, 2);
    pre();
    destroyed(1);
    want(W_ACTION, 1, 13, 2);
    assert(rules_drain_api(out, 1) == 0 && drops == 2);
    pre();
    assert(rules_drain_api(out, 1) == 1 && out[0].id == 13);

    // A replaced target cannot inherit a queued action either.
    want(W_ACTION, 1, 14, 2);
    pre();
    destroyed(2);
    assert(rules_drain_api(out, 1) == 0 && drops == 3);

    // A different world's destruction must not invalidate the server entity.
    want(W_ACTION, 1, 15);
    destroyed(1, 0x9000);
    pre();
    assert(rules_drain_api(out, 1) == 1 && out[0].id == 15 && drops == 3);

    // Missing live entity is refused even if its destruction notification has not arrived.
    want(W_ACTION, 1, 16);
    pre();
    test_exists[1] = false;
    assert(rules_drain_api(out, 1) == 0 && drops == 4);
    test_exists[1] = true;
    assert(warnings == 0);

    want(W_ACTION, 1, 17);
    pre();
    want(W_ACTION, 1, 18);
    KilnWorldEvent stopped{};
    stopped.kind = KILN_WORLD_SERVER;
    stopped.event = KILN_WORLD_STOPPING;
    world_event(&stopped, nullptr);
    assert(g_work.empty() && g_want.empty() && g_lives.empty() && !g_life_storage);
    pre();
    want(W_ACTION, 1, 19);
    assert(g_want.back().life != original);
    rules_lifetime_unload(nullptr);
    assert(g_want.empty() && g_lives.empty() && !subs().life_destroy &&
           sub_count(gf::spawn::destroyEntity::kStableId) == 0);  // the unload unsubscribed its observer

    // Unknown builds retain ID-based behaviour, with one warning for repeated actions.
    test_symbol = false;
    reset_gf();
    rules_lifetime_init();
    want(W_ACTION, 1, 20);
    want(W_ACTION, 1, 21);
    pre();
    assert(rules_drain_api(out, 2) == 2 && out[0].id == 20 && out[1].id == 21 && warnings == 1);
    want(W_ACTION, 1, 22);
    pre();
    assert(rules_drain_api(out, 1) == 1 && warnings == 1);
    test_symbol = true;
    test_lifecycle = false;
    reset_gf();
    rules_lifetime_init();
    assert(!subs().life_destroy);
    api.size = offsetof(KilnApi, side);  // old core: do not read appended lifecycle entries
    rules_lifetime_init();
    assert(!subs().life_destroy);

    // Subscription churn: rules that come and go subscribe/unsubscribe ConstraintEval and ActionExec at most
    // kMaxRounds times; after that the subscriptions stay parked through idle spells and the next use adds none.
    api.size = sizeof api;
    test_lifecycle = true;
    reset_gf();
    L.ctx_dyn = 0;
    rules_resolve();
    assert(rules_dispatcher_resolved());
    g_entry_installs = 0;
    for (int i = 0; i < 200; ++i) {
        assert(rules_ensure_hooks() && g_rule_hooks);
        assert(sub_count(gf::creatures::constraintEval::kStableId) == 1 &&
               sub_count(gf::creatures::actionExec::kStableId) == 1);
        rules_unhook_if_idle();  // nothing uses them (no handlers, no arsenal rules, no overrides)
        assert(!g_rule_hooks);
        const uint32_t want_subs = (i + 1) < static_cast<int>(kMaxRounds) ? 0u : 1u;
        assert(sub_count(gf::creatures::constraintEval::kStableId) == want_subs &&
               sub_count(gf::creatures::actionExec::kStableId) == want_subs);
    }
    assert(g_rule_rounds == kMaxRounds);
    assert(g_entry_installs == 2);  // one physical entry hook per function across all rounds
    assert(rules_ensure_hooks() && g_rule_hooks && g_rule_rounds == kMaxRounds);

    // bugs-1206 (owner-retire-p2): the core revoked owner 70 (a stopped Greeneye generation). The owner-retiring
    // observer's admission part (creatures.cpp: mark, then rules_close_owner) takes its job handlers at once, on the
    // revoking thread, so its next generation (owner 80) registers the same id; owner 70's later handler is refused and
    // its later removal leaves owner 80's handler alone.
    const KilnRuleJobFn old_fn = [](KilnEntity, uint32_t, uint32_t, void*) -> uint32_t { return 1; };
    const KilnRuleJobFn new_fn = [](KilnEntity, uint32_t, uint32_t, void*) -> uint32_t { return 2; };
    assert(rules_job_handler_api(70, 5, old_fn, nullptr) == KILN_OK && handler(5).fn.load() == old_fn);
    assert(rules_job_handler_api(70, 6, old_fn, nullptr) == KILN_OK);
    assert(rules_job_handler_api(80, 5, new_fn, nullptr) == KILN_ERR_INVALID_ARGUMENT);  // a live owner's id stays its own
    std::thread revoker([] {  // a client world's thread
        kiln::retire::mark(70);
        rules_close_owner(70);
    });
    revoker.join();
    int retire_failures = 0;
    auto check = [&](bool ok, const char* what) {
        if (!ok) ++retire_failures, std::cerr << "FAIL owner-retire: " << what << "\n";
    };
    check(!handler(5).fn.load() && !handler(6).fn.load(), "the revoked owner's handlers are gone at the revoke");
    check(rules_job_handler_api(80, 5, new_fn, nullptr) == KILN_OK, "the next generation registers the same id");
    check(handler(5).fn.load() == new_fn && handler(5).owner == 80, "the id is the next generation's");
    check(rules_job_handler_api(70, 7, old_fn, nullptr) == KILN_ERR_REVOKED, "the revoked owner's later handler is refused");
    check(!handler(7).fn.load(), "nothing of the revoked owner's was stored");
    check(rules_job_handler_api(70, 5, nullptr, nullptr) == KILN_OK && handler(5).fn.load() == new_fn,
          "the revoked owner's later removal leaves the next generation's handler");
    check(live_handlers() == 1, "one handler left");

    // review-owner-retire-p2: the observer frees an id on the revoking thread while job threads run, and the next
    // generation may take it at once. A dispatch that loaded the revoked generation's function before that must never
    // call it with the next generation's user. Here the close and the new registration land inside the dispatch, in
    // ctx_entity (a compiler that evaluates the call's arguments left to right reads the user after it).
    static int old_tag = 11, new_tag = 22;
    static int got = 0, calls = 0;
    const KilnRuleJobFn tagged_old = [](KilnEntity, uint32_t, uint32_t, void* user) -> uint32_t {
        ++calls;
        got = *static_cast<int*>(user);
        return 1;
    };
    const KilnRuleJobFn tagged_new = [](KilnEntity, uint32_t, uint32_t, void*) -> uint32_t { return 1; };
    check(rules_job_handler_api(90, 9, tagged_old, &old_tag) == KILN_OK, "owner 90 takes id 9");
    static KilnRuleJobFn s_new = nullptr;
    s_new = tagged_new;
    g_on_current_entity = [] {
        g_on_current_entity = nullptr;
        kiln::retire::mark(90);
        rules_close_owner(90);
        rules_job_handler_api(91, 9, s_new, &new_tag);
    };
    uint8_t job_ctx[16]{};
    RuleCond job_cond{};
    job_cond.kind = KILN_RC_JOB;
    job_cond.id = 9;
    job_cond.index = rules_job_index(9);
    eval_kiln(job_ctx, &job_cond);
    g_on_current_entity = nullptr;
    check(!calls || got == old_tag, "a revoked generation's handler never gets the next generation's user");
    check(handler(9).fn.load() == tagged_new && handler(9).owner == 91, "id 9 is the next generation's");
    {
        // RAII TLS guard regression: PickGuard and BypassGuard always restore TLS state even on unwind.
        assert(!t_pick.active && !t_bypass_select);
        try {
            PickGuard pg(Pick{true, 3, 0x5u});
            assert(t_pick.active && t_pick.forced == 3 && t_pick.allow == 0x5u);
            throw 42;
        } catch (int) {
        }
        check(!t_pick.active && t_pick.forced == -1 && t_pick.allow == ~0u,
              "PickGuard restores t_pick on exception unwind");
        bool saw_bypass = false;
        auto sel_fake = gf::creatures::selectAttack::set_fake([&](void* out, void*, uint64_t) -> void* {
            saw_bypass = t_bypass_select;
            return out;
        });
        uint8_t sel_out[32]{};
        uint8_t sel_ctx[16]{};
        assert(call_orig_select(sel_out, sel_ctx, 0) == sel_out);
        check(saw_bypass && !t_bypass_select, "call_orig_select scopes t_bypass_select via RAII BypassGuard");
        // The old hook's original was the continuation below Kiln's link: a subscriber above Kiln's override (priority 0)
        // saw the game's SelectAttack once, never Kiln's own re-asks; one below it sees them, as the game's own calls.
        int above = 0, below = 0;
        auto hi = gf::creatures::selectAttack::before(KilnOwner{77}, [&](gf::creatures::selectAttack::BeforeEvent&) { ++above; }, 10);
        auto lo = gf::creatures::selectAttack::before(KilnOwner{77}, [&](gf::creatures::selectAttack::BeforeEvent&) { ++below; }, -10);
        assert(hi && lo);
        assert(call_orig_select(sel_out, sel_ctx, 0) == sel_out);
        check(above == 0 && below == 1, "call_orig_select runs downstream of Kiln's override (subscribers above it see no re-ask)");
        hi.reset();
        lo.reset();
        sel_fake.reset();
    }
    const int pick_failures = test_attack_picks() + test_no_table_is_full();
    if (pick_failures) {
        std::cerr << "creatures attack picks, conditions and handlers: " << pick_failures << " failure(s)\n";
        rules_lifetime_unload(nullptr);
        kiln::gate::functions::bind(nullptr);
        g_gf.reset();
        return 1;
    }
    if (retire_failures) {
        std::cerr << "creatures rule queue owner-retire: " << retire_failures << " failure(s)\n";
        rules_lifetime_unload(nullptr);
        kiln::gate::functions::bind(nullptr);
        g_gf.reset();
        return 1;
    }
    rules_lifetime_unload(nullptr);
    kiln::gate::functions::bind(nullptr);
    g_gf.reset();
    std::cout << "creatures rule queue: normal, replacement, target, lifecycle, fallback, link churn, owner-retire, attack pick, condition and handler tests passed\n";
}

// Arsenals whose selection waits for a picker: as many as mods make (the list had 32 places, a number of Kiln's), asked on job
// threads while the tick adds, removes and publishes.
int test_attack_picks() {
    using namespace kcr;
    int failures = 0;
    auto check = [&](bool ok, const char* what) {
        if (!ok) ++failures, std::cerr << "FAIL: " << what << "\n";
    };
    const auto arsenal = [](uint32_t i) {
        KilnGuid g{};
        std::memcpy(g.b, &i, 4);
        g.b[7] = static_cast<uint8_t>(255 - i % 7);  // they are not added in the order of their ids
        return g;
    };
    g_attack_hooks.store(true, std::memory_order_release);
    g_ctx_arsenal = 8;
    auto hook = gf::creatures::selectAttack::override_fn(KilnOwner{77}, &on_select, 0, 0, "test/SelectAttack");
    auto game = gf::creatures::selectAttack::set_fake([](void* out, void*, uint64_t) -> void* {
        static_cast<uint8_t*>(out)[0] = 7;
        return out;
    });
    assert(hook);
    // the game asks for a creature's next attack, with this arsenal: true when it waits for a picker
    const auto waits = [&](uint32_t i) {
        KilnGuid g = arsenal(i);
        uint8_t* record = g.b;
        uint8_t ctx[16]{}, out[0x20]{};
        std::memcpy(ctx + 8, &record, 8);
        const auto rc = gf::creatures::selectAttack::invoke_for_test(out, ctx, 0);
        return rc.ok() && out[0] == kNoAttack;
    };
    const auto pick = [&](KilnOwner owner, uint32_t i, uint32_t on) {
        const KilnGuid g = arsenal(i);
        return attack_pick_arsenal_api(owner, &g, on);
    };
    constexpr uint32_t kMany = 100;
    bool added = true, all = true;
    for (uint32_t i = 0; i < kMany; ++i) added &= pick(101 + i % 2, i, 1) == KILN_OK;
    rules_publish();
    for (uint32_t i = 0; i < kMany; ++i) all &= waits(i);
    check(added, "more than 32 arsenals can have a picker");
    check(all, "every one of them waits for its picker");
    check(!waits(kMany), "an arsenal without a picker keeps the game's choice");

    check(pick(101, 4, 1) == KILN_OK && pick(102, 4, 1) == KILN_OK, "asking twice, and a second owner for the same arsenal");
    check(pick(102, 6, 0) == KILN_OK, "ending what this owner does not have is no error");
    check(pick(101, 4, 0) == KILN_OK && pick(101, 8, 0) == KILN_OK, "ending two");
    rules_publish();
    check(waits(6), "another owner cannot end it");
    check(waits(4), "the second owner's is still there");
    check(!waits(8), "one ended keeps the game's choice");
    check(waits(0) && waits(10) && waits(99), "its neighbours still wait");

    rules_release_owner(101);
    rules_publish();
    bool odd = true, even = false;
    for (uint32_t i = 1; i < kMany; i += 2) odd &= waits(i);
    for (uint32_t i = 0; i < kMany; i += 2) even |= i != 4 && waits(i);
    check(odd && !even && waits(4), "an owner's removal takes its own, and only them");

    // A job thread reads what the last Pre published while the tick changes the list; a step's jobs end before the next one.
    std::atomic<int> wrong{0};
    for (uint32_t step = 0; step < 200; ++step) {
        std::vector<std::thread> jobs;
        for (int j = 0; j < 3; ++j)
            jobs.emplace_back([&, j] {
                for (uint32_t k = 0; k < 24; ++k) {
                    if (!waits(1 + 2 * ((k * 5 + static_cast<uint32_t>(j)) % 50))) ++wrong;
                    if (waits(5000 + k)) ++wrong;
                    waits(1000 + step - k % 4);
                }
            });
        if (pick(103, 1000 + step, 1) != KILN_OK) ++wrong;
        if (step >= 40 && pick(103, 1000 + step - 40, 0) != KILN_OK) ++wrong;
        rules_publish();
        for (auto& t : jobs) t.join();
    }
    check(wrong == 0, "jobs read whole lists while the tick grows and shrinks them");
    check(waits(1199) && waits(1160) && !waits(1159), "the newest list is the one read");

    // A creature that waits is asked about once, and again whenever that answer cannot come any more.
    const auto asks = [&] {
        want(W_PICK, 2);
        rules_pre_work();
        const bool asked = !g_work.empty() && g_work.back().work.kind == KILN_RULE_WORK_PICK;
        g_work.clear();
        return asked;
    };
    g_want.clear();
    g_work.clear();
    check(asks() && !asks(), "one ask while its answer is open");
    KilnAttackOverride answer{};
    answer.size = sizeof answer;
    answer.forced = -1;
    answer.allow = ~0u;
    check(attack_override_api(102, 2, &answer) == KILN_OK && attack_override_api(102, 2, nullptr) == KILN_OK && asks(), "an ended answer is asked for again");
    check(attack_override_api(102, 2, &answer) == KILN_OK, "answered by an owner that goes");
    rules_release_owner(102);
    check(asks(), "an owner that went with its answer leaves no creature waiting");
    check(attack_override_api(103, 2, nullptr) == KILN_OK, "open again");
    g_work.assign(kMaxQueue, Work{});
    want(W_PICK, 2);
    want(W_CONDITION, 2, 9);
    rules_pre_work();
    g_work.clear();
    want(W_CONDITION, 2, 9);
    rules_pre_work();
    check(g_work.size() == 1 && g_work.back().work.kind == KILN_RULE_WORK_CONDITION, "a condition a full queue dropped is asked again");
    g_work.clear();
    check(asks(), "a pick a full queue dropped is asked again");
    g_tracks.clear();

    rules_release_owner(103);
    rules_publish();
    check(!waits(1) && !waits(1199) && !g_any_override.load(), "nothing waits after the last owner went");
    g_attack_hooks.store(false, std::memory_order_release);
    g_ctx_arsenal = -1;
    std::lock_guard lock(g_want_mu);
    g_want.clear();
    return failures;
}

// Conditions, job handlers and a creature's buffs: as many as mods make (256, 64 and 12 were numbers of Kiln's), read on job
// threads while other threads add some.
int test_no_table_is_full() {
    using namespace kcr;
    int failures = 0;
    auto check = [&](bool ok, const char* what) {
        if (!ok) ++failures, std::cerr << "FAIL: " << what << "\n";
    };
    uint8_t ctx[16]{};
    const auto holds = [&](uint32_t kind, uint32_t id, uint32_t e, uint32_t arg = 0) {
        RuleCond c{};
        c.kind = static_cast<uint8_t>(kind);
        c.id = id;
        c.index = kind == KILN_RC_JOB ? rules_job_index(id) : kind == KILN_RC_CONDITION ? rules_condition_index(id) : 0;
        c.arg = arg;
        t_entity = e;
        const bool v = eval_kiln(ctx, &c);
        t_entity = 0;
        return v;
    };
    const auto asked = [&] {  // the conditions the tick side is asked for now
        rules_pre_work();
        std::vector<uint32_t> ids;
        for (const Work& w : g_work)
            if (w.work.kind == KILN_RULE_WORK_CONDITION) ids.push_back(w.work.id);
        g_work.clear();
        return ids;
    };
    g_tracks.clear();
    rules_publish();
    asked();

    // ---- conditions: 1,000 slots in a row and two far away ----
    std::vector<uint32_t> slots{4'000'000'000u, 70'000};
    for (uint32_t i = 0; i < 1000; ++i) slots.push_back(i);
    bool no_value = true;
    for (const uint32_t s : slots) no_value &= !holds(KILN_RC_CONDITION, s, 1);
    check(no_value, "a condition without a value is false");
    check(asked() == slots, "each is asked for, under its own number");
    for (const uint32_t s : slots) holds(KILN_RC_CONDITION, s, 1);
    check(asked().empty(), "and once");
    bool set = true, right = true, counted = true;
    const auto value = [](uint32_t s) { return s % 3 == 1; };
    for (const uint32_t s : slots) set &= rules_condition_set_api(1, s, value(s)) == KILN_OK;
    rules_publish();
    for (const uint32_t s : slots) right &= holds(KILN_RC_CONDITION, s, 1) == value(s);
    check(set && right, "more than 256 conditions have a value each");
    check(!holds(KILN_RC_CONDITION, 4, 2) && asked() == std::vector<uint32_t>{4}, "another creature has none of them");
    for (const uint32_t s : slots) {
        uint64_t evaluated = 0, truthy = 0;
        counted &= rules_condition_stats_api(s, &evaluated, &truthy) == KILN_OK && evaluated == (s == 4 ? 4u : 3u) && truthy == (value(s) ? 1u : 0u);
    }
    check(counted, "each counts its own reads");
    uint64_t evaluated = 7, truthy = 7;
    check(rules_condition_stats_api(123'456, &evaluated, &truthy) == KILN_OK && !evaluated && !truthy, "a slot nobody uses has no reads");
    check(rules_condition_set_api(1, 70'000, 0) == KILN_OK, "a value changes");
    rules_publish();
    check(!holds(KILN_RC_CONDITION, 70'000, 1) && holds(KILN_RC_CONDITION, 4'000'000'000u, 1) == value(4'000'000'000u), "only that one");
    check(rules_condition_clear_api(301) == KILN_OK && rules_condition_clear_api(123'456) == KILN_OK, "a slot is forgotten");
    rules_publish();
    check(!holds(KILN_RC_CONDITION, 301, 1) && asked() == std::vector<uint32_t>{301}, "it has no value, and is asked for again");
    check(rules_condition_stats_api(301, &evaluated, &truthy) == KILN_OK && evaluated == 1 && !truthy, "its counters began again");
    right = true;
    for (uint32_t s = 0; s < 1000; ++s)
        if (s != 301) right &= holds(KILN_RC_CONDITION, s, 1) == value(s);
    check(right && asked().empty(), "its neighbours keep theirs");
    // one a full queue dropped has no value yet: a row published meanwhile does not answer it with false for good
    g_work.assign(kMaxQueue, Work{});
    const bool dropped = !holds(KILN_RC_CONDITION, 5'000'000, 1);
    rules_pre_work();
    g_work.clear();
    g_dirty = true;
    rules_publish();
    check(dropped && !holds(KILN_RC_CONDITION, 5'000'000, 1) && asked() == std::vector<uint32_t>{5'000'000},
          "one a full queue dropped is asked again after its row was published");

    // ---- buffs: every one a creature has ----
    for (uint32_t i = 0; i < 38; ++i) g_tracks[1].buffs.push_back(900 + i);
    g_tracks[3].buffs = {950};
    g_dirty = true;
    rules_publish();
    bool buffs = true;
    for (uint32_t i = 0; i < 38; ++i) buffs &= holds(KILN_RC_BUFF, 900 + i, 1);
    check(buffs && !holds(KILN_RC_BUFF, 950, 1) && holds(KILN_RC_BUFF, 950, 3) && !holds(KILN_RC_BUFF, 900, 3), "each creature has all of its buffs, and no other's");

    // ---- job handlers: any id ----
    const KilnRuleJobFn fn = [](KilnEntity, uint32_t id, uint32_t arg, void* user) -> uint32_t {
        return static_cast<uint32_t>(reinterpret_cast<uintptr_t>(user)) == id && arg == id + 7;
    };
    const auto user_of = [](uint32_t id) { return reinterpret_cast<void*>(static_cast<uintptr_t>(id)); };
    std::vector<uint32_t> ids{4'000'000'000u, 70'000};
    for (uint32_t i = 100; i < 1100; ++i) ids.push_back(i);
    check(!holds(KILN_RC_JOB, 500, 1), "a rule may name a handler before it is there");
    bool taken = true, ran = true;
    for (const uint32_t id : ids) taken &= rules_job_handler_api(200 + id % 2, id, fn, user_of(id)) == KILN_OK;
    for (const uint32_t id : ids) ran &= holds(KILN_RC_JOB, id, 1, id + 7);
    check(taken && ran, "more than 63 handlers run, each with its own user and argument");
    check(rules_job_handler_api(200, 0, fn, nullptr) == KILN_ERR_INVALID_ARGUMENT, "0 is no id");
    check(rules_job_handler_api(201, 500, fn, nullptr) == KILN_ERR_INVALID_ARGUMENT, "an id has one owner");
    const uint32_t before = live_handlers();
    rules_close_owner(201);
    bool gone = true, kept = true;
    for (const uint32_t id : ids) (id % 2 ? gone : kept) &= holds(KILN_RC_JOB, id, 1, id + 7) == (id % 2 == 0);
    check(gone && kept && live_handlers() == before - 500, "an owner's removal takes its own, and only them");

    // Job threads read conditions and handlers while another thread registers handlers and the tables grow under them.
    std::atomic<uint32_t> made{0};
    std::atomic<int> wrong{0};
    constexpr uint32_t kMore = 6000, kFrom = 10'000;
    std::vector<std::thread> jobs;
    for (uint32_t j = 0; j < 3; ++j)
        jobs.emplace_back([&, j] {
            uint8_t job_ctx[16]{};
            t_entity = 1;
            for (uint32_t k = j, n = 0; n < kMore; ++k) {
                n = made.load(std::memory_order_acquire);
                if (!n) continue;
                RuleCond c{};
                c.kind = KILN_RC_JOB;
                c.id = kFrom + (k * 7919u) % n;
                c.index = rules_job_index(c.id);
                c.arg = c.id + 7;
                if (!eval_kiln(job_ctx, &c)) ++wrong;
                c.index = 4'000'000'000u;  // no such entry
                if (eval_kiln(job_ctx, &c)) ++wrong;
                c.kind = KILN_RC_CONDITION;
                c.id = k % 1000 == 301 ? 300 : k % 1000;
                c.index = rules_condition_index(c.id);
                if (eval_kiln(job_ctx, &c) != value(c.id)) ++wrong;
            }
            t_entity = 0;
        });
    for (uint32_t i = 0; i < kMore; ++i) {
        if (rules_job_handler_api(202, kFrom + i, fn, user_of(kFrom + i)) != KILN_OK) ++wrong;
        rules_condition_index(2000 + i);
        made.store(i + 1, std::memory_order_release);
    }
    for (auto& t : jobs) t.join();
    check(wrong == 0, "jobs read whole tables while they grow");
    KilnRulesStatus status{};
    status.size = sizeof status;
    check(rules_status_api(&status) == KILN_OK && status.handlers == live_handlers() && status.handlers > kMore, "the status counts them all");
    for (const KilnOwner o : {80u, 91u, 200u, 202u}) rules_close_owner(o);
    check(!live_handlers(), "and none after their owners went");

    // ---- the job handlers read back (since 1.0: rules_job_handler_get, rules_job_handlers): whose an id is ----
    uint32_t n = 77;
    check(rules_job_handlers_api(nullptr, 0, &n) == KILN_OK && n == 0, "read: no handler after their owners went");
    const size_t named_before = g_handler_index.size();
    KilnRuleJobHandlerInfo one{};
    one.size = sizeof one;
    check(rules_job_handler_get_api(12'345, &one) == KILN_ERR_NOT_FOUND && g_handler_index.size() == named_before,
          "read: an id never named is not there, and reading it names nothing");
    check(rules_job_handler_api(300, 42, fn, user_of(42)) == KILN_OK && rules_job_handler_api(300, 7, fn, user_of(7)) == KILN_OK &&
              rules_job_handler_api(301, 1'000'000, fn, nullptr) == KILN_OK,
          "read: owners 300 and 301 register");
    rules_job_index(99);  // a rule names 99 without a handler
    check(rules_job_handlers_api(nullptr, 0, &n) == KILN_OK && n == 3, "read: three handlers; a named id without one is none");
    check(rules_job_handler_get_api(99, &one) == KILN_ERR_NOT_FOUND, "read: a rule's id without a handler is not found");
    one = {};
    one.size = sizeof one;
    check(rules_job_handler_get_api(42, &one) == KILN_OK && one.id == 42 && one.owner == 300 && one.size == sizeof one,
          "read: an id reads its owner");
    struct Wide {  // a newer caller's longer record: the size it set stays, and so does its tail
        KilnRuleJobHandlerInfo info;
        uint64_t tail;
    } wide[3];
    for (auto& w : wide) w.info.size = 0xDEAD, w.tail = 0xFEEDu;
    wide[0].info.size = sizeof(Wide);
    check(rules_job_handlers_api(&wide[0].info, 2, &n) == KILN_OK && n == 3, "read: a short list counts every handler");
    check(wide[0].info.id == 7 && wide[0].info.owner == 300 && wide[1].info.id == 42 && wide[1].info.owner == 300,
          "read: by id, at the caller's stride");
    check(wide[0].info.size == sizeof(Wide) && wide[1].info.size == sizeof(Wide) && wide[0].tail == 0xFEEDu &&
              wide[1].tail == 0xFEEDu && wide[2].info.size == 0xDEAD,
          "read: each row's size is the stride, the tails stay, nothing past capacity is written");
    KilnRuleJobHandlerInfo all[4]{};
    all[0].size = sizeof all[0];
    check(rules_job_handlers_api(all, 4, &n) == KILN_OK && n == 3 && all[2].id == 1'000'000 && all[2].owner == 301 && all[3].id == 0,
          "read: every handler, the last one past them untouched");
    KilnRuleJobHandlerInfo short_rec{};
    short_rec.size = sizeof short_rec - 1;
    check(rules_job_handler_get_api(0, &one) == KILN_ERR_INVALID_ARGUMENT && rules_job_handler_get_api(42, nullptr) == KILN_ERR_INVALID_ARGUMENT &&
              rules_job_handler_get_api(42, &short_rec) == KILN_ERR_INVALID_ARGUMENT && short_rec.id == 0,
          "read: get refuses id 0, no record and a short one, and writes nothing then");
    check(rules_job_handlers_api(all, 1, nullptr) == KILN_ERR_INVALID_ARGUMENT && rules_job_handlers_api(nullptr, 1, &n) == KILN_ERR_INVALID_ARGUMENT &&
              rules_job_handlers_api(&short_rec, 1, &n) == KILN_ERR_INVALID_ARGUMENT && rules_job_handlers_api(&short_rec, 0, &n) == KILN_OK && n == 3,
          "read: the list refuses no count, and a capacity without a whole record; capacity 0 only counts");
    check(rules_job_handler_api(300, 7, nullptr, nullptr) == KILN_OK && rules_job_handler_get_api(7, &one) == KILN_ERR_NOT_FOUND,
          "read: a handler NULL removed is gone");
    kiln::retire::mark(301);  // the revoke began; rules_close_owner has not run yet
    check(rules_job_handler_get_api(1'000'000, &one) == KILN_ERR_NOT_FOUND && rules_job_handlers_api(all, 4, &n) == KILN_OK && n == 1 &&
              all[0].id == 42,
          "read: an owner being revoked has none from the moment the revoke began");
    rules_close_owner(301);
    // read while another thread registers and the tables grow (ThreadSanitizer in run.sh)
    std::atomic<bool> reading{true};
    std::atomic<int> bad{0};
    std::thread reader([&] {
        KilnRuleJobHandlerInfo rows[8]{};
        while (reading.load(std::memory_order_acquire)) {
            uint32_t c = 0;
            rows[0].size = sizeof rows[0];
            if (rules_job_handlers_api(rows, 8, &c) != KILN_OK || c < 1) ++bad;
            for (uint32_t i = 1; i < std::min<uint32_t>(c, 8); ++i)
                if (rows[i].id <= rows[i - 1].id || !rows[i].owner) ++bad;
        }
    });
    for (uint32_t i = 0; i < 2000; ++i)
        if (rules_job_handler_api(302, 50'000 + i, fn, nullptr) != KILN_OK) ++bad;
    reading.store(false, std::memory_order_release);
    reader.join();
    check(bad == 0 && rules_job_handlers_api(nullptr, 0, &n) == KILN_OK && n == 2001, "read: lists stay whole while handlers come");
    for (const KilnOwner o : {300u, 302u}) rules_close_owner(o);
    check(rules_job_handlers_api(nullptr, 0, &n) == KILN_OK && n == 0, "read: none once their owners went");
    g_tracks.clear();
    {
        // U13: queue overflow keeps dropping past kMaxQueue, and logs once with the dropped count on Pre.
        std::lock_guard lock(g_want_mu);
        g_want.clear();
    }
    g_work.clear();
    g_queue_dropped.store(0, std::memory_order_relaxed);
    g_queue_drop_warned = false;
    const int warnings_before = warnings;
    for (size_t i = 0; i < kMaxQueue + 5; ++i) want(W_CONDITION, 1, static_cast<uint32_t>(i));
    pre();
    check(warnings == warnings_before + 1, "U13: queue overflow warns once on Pre with drop count");
    for (size_t i = 0; i < kMaxQueue + 5; ++i) want(W_CONDITION, 1, static_cast<uint32_t>(i));
    pre();
    check(warnings == warnings_before + 1, "U13: repeated overflow does not spam warnings");
    g_tracks.clear();
    g_work.clear();
    std::lock_guard lock(g_want_mu);
    g_want.clear();
    return failures;
}
