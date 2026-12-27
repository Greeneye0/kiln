// SPDX-License-Identifier: MIT
// kiln.creatures' PreferTarget (rules.cpp: target_prefer_api, rules_pre_work, rules_release_owner) over a fake of kiln.world's
// frame ai.target binder (kiln.internal.world.aitarget): the API, timer and expiry stay kiln.creatures'; every byte is the
// binder's, under the stored calling owner; every way a preference ends releases its claim and never asks for "target
// none"; a new server world ends them without a call. No game, no Wine.
// Since 0.2.0-dev.33.2 also target_forget (CreatureRef.ForgetTarget, VillagerCombat.ClearTarget): one binder forget per call
// with one claim under the calling mod; the claim stays until the binder reported the forget and then goes back with the
// next Pre; the owner's removal and a new world end the ones still waiting.
#include <algorithm>
#include <cassert>
#include <cstdarg>
#include <cstdio>
#include <limits>
#include <memory>
#include <string>
#include <vector>
#include "services/game_functions_core.h"
#include "../../world/kiln_world_aitarget_internal.h"  // the binder's table this test fakes
#include "../rules.cpp"

namespace {
int failed = 0, passed = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    ok ? ++passed : ++failed;
}
bool exists[8] = {false, true, true, true, true, true, true, true};
int raw_writes = 0;
uintptr_t the_world = 0x1000;
struct Call {
    char op;  // 'p' prefer, 'r' release
    KilnOwner owner;
    KilnEntity e, target;
    std::string source;
};
std::vector<Call> calls;
KilnResult ready_rc = KILN_OK, prefer_rc = KILN_OK, forget_rc = KILN_OK;
bool tick_ok = true, binder_here = true;
// what reached the binder's forget (target_forget) and forget_release
struct Forget {
    KilnOwner service;
    KilnEntity creature;
    uint32_t count;           // entities named
    KilnEntity entity;        // the first
    uint32_t claim_count;     // its claims
    uint64_t hold;            // the first claim
    KilnOwner claim_owner;
    std::string source;
    KilnAiTargetForgetFn done;
    void* user;
};
struct Released {
    KilnOwner service;
    std::vector<uint64_t> holds;
};
std::vector<Forget> forgets;
std::vector<Released> released;
KilnWorldAiTargetInternalApi target_table{};
std::unique_ptr<kiln::gate::GameFunctionsCore> g_gf;
KilnWorldEventFn world_event = nullptr;
std::vector<std::string> logs;
}  // namespace

namespace kcr {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
uint64_t g_step = 1;
Layout L;
Fns fn;
Features F;
ArsenalLayout AL;
void logf(int, const char* fmt, ...) {
    char text[1024];
    va_list args;
    va_start(args, fmt);
    std::vsnprintf(text, sizeof text, fmt, args);
    va_end(args);
    logs.emplace_back(text);
}
bool on_tick() { return tick_ok; }
uintptr_t world() { return the_world; }
bool entity_exists(KilnEntity e) { return e < 8 && exists[e]; }
bool allow_seh_io = false;
std::vector<KilnEntity> walker_stops;
uint8_t component_bytes[64];
void* component(KilnEntity e, uint32_t, uint32_t* n) {
    if (n) *n = sizeof component_bytes;
    return entity_exists(e) ? component_bytes : nullptr;
}
bool seh_read(const void* p, void* out, size_t n) {
    if (!allow_seh_io) return false;
    std::memcpy(out, p, n);
    return true;
}
bool seh_write(void* p, const void* in, size_t n) {
    if (!allow_seh_io) return ++raw_writes, false;
    std::memcpy(p, in, n);
    return true;
}
bool seh_current_entity(void*, uint32_t* out) { return *out = 0, false; }
RuleUses arsenal_uses() { return {}; }
bool brains_switch_for(KilnEntity) { return true; }
void brains_stop_walker(KilnEntity e) { walker_stops.push_back(e); }
void arsenal_release_owner(KilnOwner) {}
}  // namespace kcr

namespace {
using namespace kcr;
size_t count(char op) {
    size_t n = 0;
    for (const auto& c : calls) n += c.op == op;
    return n;
}
void reset() {
    g_prefer.clear();
    g_forgets.clear();
    g_forgets_ran.clear();
    g_ai_off.clear();
    g_forget_world = 0;
    calls.clear();
    forgets.clear();
    released.clear();
    walker_stops.clear();
    allow_seh_io = false;
    std::memset(component_bytes, 0, sizeof component_bytes);
    raw_writes = 0;
    ready_rc = prefer_rc = forget_rc = KILN_OK;
    tick_ok = true;
    binder_here = true;
    g_target_api = nullptr;  // asked for again (a test may have taken the binder away)
    the_world = 0x1000;
    g_test_tick_ms = 1000;
}

void test_prefer_through_the_binder() {
    reset();
    check(target_prefer_api(501, 2, 3, 5.f) == KILN_OK && calls.size() == 1 && calls[0].op == 'p' && calls[0].owner == 501 &&
              calls[0].e == 2 && calls[0].target == 3 && calls[0].source == "CreatureRef.PreferTarget",
          "test_prefer_through_the_binder: the claim goes to the binder under the calling owner");
    rules_pre_work();
    check(calls.size() == 2 && calls[1].op == 'p' && calls[1].owner == 501 && calls[1].target == 3,
          "test_prefer_through_the_binder: every Pre reasserts it with the stored owner, not kiln.creatures'");
    check(raw_writes == 0, "test_prefer_through_the_binder: no byte of it is written here");
    ready_rc = KILN_ERR_UNAVAILABLE;
    calls.clear();
    check(target_prefer_api(502, 4, 3, 5.f) == KILN_ERR_UNAVAILABLE && calls.empty() && !g_prefer.count(4),
          "test_prefer_through_the_binder: without the binder it is unavailable, no raw fallback");
    check(!logs.empty() && logs.back().find("PreferTarget") != std::string::npos &&
              logs.back().find("test: both target components must be READY") != std::string::npos,
          "test_prefer_through_the_binder: an unavailable binder reports its actual reason, not only a result code");
    ready_rc = KILN_OK;
    prefer_rc = KILN_ERR_NOT_FOUND;
    check(target_prefer_api(502, 4, 3, 5.f) == KILN_ERR_NOT_FOUND && !g_prefer.count(4),
          "test_prefer_through_the_binder: a claim the binder refuses is not kept");
    prefer_rc = KILN_OK;
    exists[6] = false;
    check(target_prefer_api(502, 4, 6, 5.f) == KILN_ERR_NOT_FOUND && target_prefer_api(502, 6, 3, 5.f) == KILN_ERR_NOT_FOUND,
          "test_prefer_through_the_binder: a missing creature or target is NOT_FOUND as before");
    exists[6] = true;
}

void test_prefer_queue_refusal_ends_untracked_claim() {
    reset();
    // The backend installs the claim before Binder::internal tries its queue. A full queue rejects the work, not
    // that metadata: kiln.creatures must release the attempted owner because it will not retain an expiry for it.
    prefer_rc = KILN_ERR_BUFFER_TOO_SMALL;
    check(target_prefer_api(501, 2, 3, 5.f) == KILN_ERR_BUFFER_TOO_SMALL && !g_prefer.count(2) &&
              calls.size() == 2 && calls[0].op == 'p' && calls[1].op == 'r' && calls[1].owner == 501,
          "test_prefer_queue_refusal_ends_untracked_claim: a rejected new preference leaves no untracked binder claim");
    prefer_rc = KILN_OK;
    target_prefer_api(501, 2, 3, 5.f);
    calls.clear();
    prefer_rc = KILN_ERR_BUFFER_TOO_SMALL;
    check(target_prefer_api(502, 2, 5, 5.f) == KILN_ERR_BUFFER_TOO_SMALL && g_prefer.at(2).owner == 501 &&
              g_prefer.at(2).target == 3 && calls.size() == 2 && calls[1].op == 'r' && calls[1].owner == 502,
          "test_prefer_queue_refusal_ends_untracked_claim: a failed replacement ends only the attempted owner's claim");
}

void test_prefer_expiry() {
    reset();
    target_prefer_api(501, 2, 3, 2.f);
    g_test_tick_ms = 2999;
    rules_pre_work();
    check(count('r') == 0 && count('p') == 2, "test_prefer_expiry: held until it expires");
    g_test_tick_ms = 3000;
    calls.clear();
    rules_pre_work();
    check(calls.size() == 1 && calls[0].op == 'r' && calls[0].owner == 501 && calls[0].e == 2 && g_prefer.empty(),
          "test_prefer_expiry: expiry releases the owner's claim (never a target none)");
    rules_pre_work();
    check(calls.size() == 1, "test_prefer_expiry: nothing after it ended");
    // a hold of NaN seconds is no hold, an endless one lasts until it is let go: neither is a float cast out of range
    reset();
    g_test_tick_ms = 1000;
    target_prefer_api(501, 2, 3, std::numeric_limits<float>::quiet_NaN());
    target_prefer_api(502, 4, 5, std::numeric_limits<float>::infinity());
    target_prefer_api(503, 6, 7, 3e38f);
    check(g_prefer.at(2).until_ms == 1000 && g_prefer.at(4).until_ms == UINT64_MAX &&
              g_prefer.at(6).until_ms == g_prefer.at(4).until_ms,
          "test_prefer_expiry: NaN holds no time, an endless or huge hold years, never wrapped");
    target_prefer_api(501, 1, 3, 0.01f);
    check(g_prefer.at(1).until_ms == 1010, "a ten millisecond hold still lasts ten milliseconds");
    target_prefer_api(501, 1, 3, 1e9f);
    check(g_prefer.at(1).until_ms == 1'000'000'001'000ull, "a representable long hold keeps its duration");
    g_test_tick_ms = 1001;
    calls.clear();
    rules_pre_work();
    check(count('r') == 1 && !g_prefer.count(2) && g_prefer.count(4) && g_prefer.count(6),
          "test_prefer_expiry: the NaN one ends at the next pass, the endless ones stay");
    // a dead target or creature ends it the same way, under its owner
    reset();
    target_prefer_api(501, 2, 3, 60.f);
    target_prefer_api(502, 4, 5, 60.f);
    exists[3] = false;
    exists[4] = false;
    calls.clear();
    rules_pre_work();
    check(count('r') == 2 && count('p') == 0 && g_prefer.empty(),
          "test_prefer_expiry: a gone target or creature releases its claim");
    exists[3] = exists[4] = true;
}

void test_prefer_explicit_release() {
    reset();
    target_prefer_api(501, 2, 3, 60.f);
    calls.clear();
    check(target_prefer_api(502, 2, 0, 0.f) == KILN_OK && calls.empty() && g_prefer.count(2),
          "test_prefer_explicit_release: another owner's release is not this one's");
    check(target_prefer_api(501, 2, 0, 0.f) == KILN_OK && calls.size() == 1 && calls[0].op == 'r' && calls[0].owner == 501 &&
              !g_prefer.count(2),
          "test_prefer_explicit_release: ReleaseTarget releases the claim, never a target none");
    check(raw_writes == 0, "test_prefer_explicit_release: no byte written here");
    // the binder cannot write now: a release still ends the claim (it is metadata first), a new preference is refused
    target_prefer_api(501, 2, 3, 60.f);
    ready_rc = KILN_ERR_UNAVAILABLE;
    calls.clear();
    check(target_prefer_api(501, 2, 0, 0.f) == KILN_OK && !g_prefer.count(2) && calls.size() == 1 && calls[0].op == 'r',
          "test_prefer_explicit_release: a release while the binder cannot write still releases the claim");
    ready_rc = KILN_OK;
    // another mod's PreferTarget replaces it: the new claim first, then the replaced owner's release
    reset();
    target_prefer_api(501, 2, 3, 60.f);
    calls.clear();
    target_prefer_api(502, 2, 5, 60.f);
    check(calls.size() == 2 && calls[0].op == 'p' && calls[0].owner == 502 && calls[1].op == 'r' && calls[1].owner == 501,
          "test_prefer_explicit_release: a replaced preference's claim is released after the new one is in");
}

void test_prefer_owner_release() {
    reset();
    target_prefer_api(501, 2, 3, 60.f);
    target_prefer_api(502, 4, 5, 60.f);
    calls.clear();
    rules_release_owner(501);
    check(calls.size() == 1 && calls[0].op == 'r' && calls[0].owner == 501 && calls[0].e == 2 && g_prefer.size() == 1,
          "test_prefer_owner_release: the owner's removal releases its claims only");
    exists[2] = false;
    target_prefer_api(501, 2, 3, 60.f);  // NOT_FOUND now: nothing kept
    exists[2] = true;
    target_prefer_api(501, 2, 3, 60.f);
    exists[2] = false;
    calls.clear();
    rules_release_owner(501);
    check(calls.size() == 1 && calls[0].op == 'r',
          "test_prefer_owner_release: a creature gone by then still has its claim released (the binder drops the work)");
    exists[2] = true;
}

void test_prefer_world_change() {
    reset();
    target_prefer_api(501, 2, 3, 60.f);
    calls.clear();
    KilnWorldEvent stopping{};
    stopping.kind = KILN_WORLD_SERVER;
    stopping.event = KILN_WORLD_STOPPING;
    check(world_event != nullptr, "test_prefer_world_change: kiln.creatures hears a server world stop");
    if (world_event) world_event(&stopping, nullptr);
    rules_pre_work();
    check(g_prefer.empty() && calls.empty(),
          "test_prefer_world_change: a stopped world's preferences end without a call into the next");
    target_prefer_api(501, 2, 3, 60.f);
    calls.clear();
    the_world = 0x2000;  // a new server world without the lifecycle event
    rules_pre_work();
    check(g_prefer.empty() && calls.empty(), "test_prefer_world_change: so do they when the world pointer changes");
    the_world = 0x1000;
}

// ---- target_forget ----

// the binder reports the forget of `f` the way it does in a Pre: once, with the result
void binder_ran(const Forget& f) {
    KilnAiTargetForgetResult r{};
    r.size = sizeof r;
    r.status = 0;  // KILN_WORLD_WRITE_DONE
    r.creature = f.creature;
    f.done(&r, f.user);
}

void test_forget_reaches_the_binder() {
    reset();
    check(target_forget_api(501, 2, 3) == KILN_OK && forgets.size() == 1, "test_forget_reaches_the_binder: the call reaches forget");
    const Forget f = forgets.empty() ? Forget{} : forgets[0];
    check(f.service == g_owner && f.creature == 2 && f.count == 1 && f.entity == 3 && f.claim_count == 1 && f.claim_owner == 501 &&
              f.hold != 0 && f.source == "CreatureRef.ForgetTarget" && f.done != nullptr,
          "test_forget_reaches_the_binder: the right creature and entity, one claim under the calling mod, kiln.creatures' namespace");
    check(released.empty() && g_forgets.size() == 1 && g_forgets.at(f.hold) == 501,
          "test_forget_reaches_the_binder: the claim is kept until the forget ran, under its owner");
    check(calls.empty() && raw_writes == 0, "test_forget_reaches_the_binder: no preference touched, no byte written here");
    // a second call is a second forget with a claim of its own (two mods, or one mod twice)
    check(target_forget_api(502, 2, 3) == KILN_OK && forgets.size() == 2 && forgets[1].hold != f.hold && forgets[1].claim_owner == 502,
          "test_forget_reaches_the_binder: every call is a forget with its own claim");
    // a target that is gone is forgotten the same: its slots may outlive it
    exists[6] = false;
    check(target_forget_api(501, 2, 6) == KILN_OK && forgets.size() == 3 && forgets[2].entity == 6,
          "test_forget_reaches_the_binder: a gone target's slots are cleared all the same");
    exists[6] = true;
    // the entity may be the creature's own hold: a preference is the binder's to keep (its timer), not asked here
    check(target_prefer_api(501, 2, 3, 5.f) == KILN_OK && target_forget_api(501, 2, 3) == KILN_OK && count('p') == 1,
          "test_forget_reaches_the_binder: a held preference is the binder's to keep, kiln.creatures asks nothing more");
}

void test_forget_refusals() {
    reset();
    check(target_forget_api(0, 2, 3) == KILN_ERR_INVALID_ARGUMENT && target_forget_api(501, 0, 3) == KILN_ERR_INVALID_ARGUMENT &&
              target_forget_api(501, 2, 0) == KILN_ERR_INVALID_ARGUMENT && forgets.empty(),
          "test_forget_refusals: no owner, creature or target is an invalid argument");
    tick_ok = false;
    check(target_forget_api(501, 2, 3) == KILN_ERR_WRONG_THREAD && forgets.empty(), "test_forget_refusals: only on the tick thread");
    tick_ok = true;
    kiln::retire::mark(590);
    check(target_forget_api(590, 2, 3) == KILN_ERR_REVOKED && forgets.empty() && g_forgets.empty(),
          "test_forget_refusals: a retired owner is revoked, nothing queued");
    exists[6] = false;
    check(target_forget_api(501, 6, 3) == KILN_ERR_NOT_FOUND && forgets.empty(), "test_forget_refusals: no such creature");
    exists[6] = true;
    logs.clear();
    ready_rc = KILN_ERR_UNAVAILABLE;
    check(target_forget_api(501, 2, 3) == KILN_ERR_UNAVAILABLE && forgets.empty() && g_forgets.empty(),
          "test_forget_refusals: without the binder it is unavailable, no raw fallback");
    check(!logs.empty() && logs.back().find("ForgetTarget unavailable") != std::string::npos &&
              logs.back().find("test: both target components must be READY") != std::string::npos,
          "test_forget_refusals: it names the call and the binder's reason in kiln.log");
    ready_rc = KILN_OK;
    // the binder's own refusals: nothing of ours stays behind, and its claim is released (it may have installed it)
    for (const KilnResult rc : {KILN_ERR_NOT_FOUND, KILN_ERR_BUFFER_TOO_SMALL, KILN_ERR_UNAVAILABLE}) {
        forgets.clear();
        released.clear();
        forget_rc = rc;
        check(target_forget_api(501, 2, 3) == rc && forgets.size() == 1 && g_forgets.empty() && released.size() == 1 &&
                  released[0].service == g_owner && released[0].holds == std::vector<uint64_t>{forgets[0].hold},
              "test_forget_refusals: a forget the binder refuses is not kept, and its claim goes back");
    }
}

void test_forget_claim_goes_back_after_it_ran() {
    reset();
    target_forget_api(501, 2, 3);
    target_forget_api(502, 4, 5);
    rules_pre_work();
    check(released.empty() && g_forgets.size() == 2,
          "test_forget_claim_goes_back_after_it_ran: a Pre before the binder ran it keeps the claim (a released claim forgets nothing)");
    binder_ran(forgets[0]);
    check(released.empty() && g_forgets.size() == 2,
          "test_forget_claim_goes_back_after_it_ran: the report only notes it (the release is not made inside the binder's step)");
    rules_pre_work();
    check(released.size() == 1 && released[0].service == g_owner && released[0].holds == std::vector<uint64_t>{forgets[0].hold} &&
              g_forgets.size() == 1 && g_forgets.count(forgets[1].hold) == 1,
          "test_forget_claim_goes_back_after_it_ran: the next Pre releases that claim only");
    rules_pre_work();
    check(released.size() == 1, "test_forget_claim_goes_back_after_it_ran: and nothing again");
    // a forget the binder reports as not done (refused write) still ends its claim
    KilnAiTargetForgetResult r{};
    r.size = sizeof r;
    r.status = 5;  // KILN_WORLD_WRITE_REFUSED
    forgets[1].done(&r, forgets[1].user);
    rules_pre_work();
    check(released.size() == 2 && g_forgets.empty(), "test_forget_claim_goes_back_after_it_ran: a report of a refused write ends it too");
}

void test_forget_owner_release() {
    reset();
    target_forget_api(501, 2, 3);
    target_forget_api(502, 4, 5);
    target_forget_api(501, 6, 7);
    check(forgets.size() == 3, "test_forget_owner_release: three forgets waiting");
    rules_release_owner(501);
    check(released.size() == 1 && released[0].service == g_owner && released[0].holds.size() == 2 &&
              std::count(released[0].holds.begin(), released[0].holds.end(), forgets[0].hold) == 1 &&
              std::count(released[0].holds.begin(), released[0].holds.end(), forgets[2].hold) == 1 && g_forgets.size() == 1 &&
              g_forgets.count(forgets[1].hold) == 1,
          "test_forget_owner_release: the owner's removal releases its waiting claims, another owner's stay");
    // one of them was reported before the removal and not handed back yet: not released twice
    reset();
    target_forget_api(501, 2, 3);
    binder_ran(forgets[0]);
    rules_release_owner(501);
    check(released.size() == 1 && g_forgets.empty(), "test_forget_owner_release: a forget that ran is released by the removal");
    rules_pre_work();
    check(released.size() == 1, "test_forget_owner_release: its report then hands nothing back again");
    // no binder any more: nothing to call, nothing kept
    reset();
    target_forget_api(501, 2, 3);
    g_target_api = nullptr;
    binder_here = false;
    rules_release_owner(501);
    check(g_forgets.empty() && released.empty(), "test_forget_owner_release: with the binder gone the claims are dropped, no call");
    binder_here = true;
}

void test_forget_world_change() {
    reset();
    target_forget_api(501, 2, 3);
    binder_ran(forgets[0]);
    target_forget_api(502, 4, 5);
    KilnWorldEvent stopping{};
    stopping.kind = KILN_WORLD_SERVER;
    stopping.event = KILN_WORLD_STOPPING;
    if (world_event) world_event(&stopping, nullptr);
    rules_pre_work();
    check(g_forgets.empty() && g_forgets_ran.empty() && released.empty(),
          "test_forget_world_change: a stopped world's claims end without a call into the next");
    target_forget_api(501, 2, 3);
    the_world = 0x2000;  // a new server world without the lifecycle event
    rules_pre_work();
    check(g_forgets.empty() && released.empty(), "test_forget_world_change: so do they when the world pointer changes");
    // a forget of the new world is kept as before
    target_forget_api(501, 2, 3);
    rules_pre_work();
    check(g_forgets.size() == 1 && released.empty(), "test_forget_world_change: and a forget made in the new world waits for its report");
    the_world = 0x1000;
}
}  // namespace

int main() {
    KilnApi api{};
    api.size = sizeof api;
    api.feature = [](KilnStr) { return true; };
    kiln::gate::GameFunctionsEnv env{};
    env.side = KILN_SIDE_SERVER;
    env.resolve_symbol = [](void*, std::string_view, uintptr_t* out) -> bool {
        *out = 0x2000;
        return true;
    };
    env.install_entry_hook = [](void*, uint32_t, uintptr_t, uint32_t, uint32_t, bool, KilnTypedFn, void*,
                                KilnHandle* out) -> KilnResult {
        *out = 1;
        return KILN_OK;
    };
    g_gf = std::make_unique<kiln::gate::GameFunctionsCore>(env);
    kiln::gate::functions::bind(g_gf->table());
    target_table.header = {sizeof target_table, KILN_WORLD_AITARGET_INTERNAL_VERSION};
    target_table.ready = [](char* why, size_t cap) {
        if (why && cap) std::snprintf(why, cap, "%s", ready_rc == KILN_OK ? "" : "test: both target components must be READY");
        return ready_rc;
    };
    target_table.prefer = [](KilnOwner o, KilnEntity e, KilnEntity t, KilnStr s) -> KilnResult {
        calls.push_back({'p', o, e, t, std::string(s.ptr, s.len)});
        return prefer_rc;
    };
    target_table.prefer_release = [](KilnOwner o, KilnEntity e, KilnStr s) -> KilnResult {
        calls.push_back({'r', o, e, 0, std::string(s.ptr, s.len)});
        return KILN_OK;
    };
    target_table.forget = [](KilnOwner service, KilnEntity creature, const KilnAiTargetSheltered* entities, uint32_t count,
                             KilnStr source, KilnAiTargetForgetFn done, void* user) -> KilnResult {
        Forget f{service, creature, count, 0, 0, 0, 0, std::string(source.ptr, source.len), done, user};
        if (count && entities) {
            f.entity = entities[0].entity;
            f.claim_count = entities[0].claim_count;
            if (f.claim_count && entities[0].claims) f.hold = entities[0].claims[0].hold, f.claim_owner = entities[0].claims[0].owner;
        }
        forgets.push_back(std::move(f));
        return forget_rc;
    };
    target_table.forget_release = [](KilnOwner service, const uint64_t* holds, uint32_t count) -> KilnResult {
        released.push_back({service, std::vector<uint64_t>(holds, holds + count)});
        return KILN_OK;
    };
    api.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string n(name.ptr, name.len);
        if (n == KILN_WORLD_AITARGET_INTERNAL_SERVICE) return binder_here ? &target_table : nullptr;
        if (n == KILN_GATE_FUNCTIONS_SERVICE && g_gf) return g_gf->table();
        return nullptr;
    };
    api.subscribe_world = [](KilnOwner, KilnWorldEventFn fn, void*, KilnHandle*) -> KilnResult {
        world_event = fn;
        return KILN_OK;
    };
    kcr::g_api = &api;
    kcr::L.world_storage = 0x20;
    kcr::rules_lifetime_init();
    test_prefer_through_the_binder();
    test_prefer_queue_refusal_ends_untracked_claim();
    test_prefer_expiry();
    test_prefer_explicit_release();
    test_prefer_owner_release();
    test_prefer_world_change();
    test_forget_reaches_the_binder();
    test_forget_refusals();
    test_forget_claim_goes_back_after_it_ran();
    test_forget_owner_release();
    test_forget_world_change();
    {
        // Turning AI off on an active creature (1 -> 0) stops its path walker so path_walking does not carry on an
        // in-progress walk while enemy01 is skipped; a second disable or an already-off entity (e.g. civilian villager)
        // does not disturb the walker, and re-enabling does not stop it.
        reset();
        allow_seh_io = true;
        g_off_enabled = 8;
        component_bytes[8] = 1;
        check(ai_switch_api(501, 2, 0) == KILN_OK && component_bytes[8] == 0 && walker_stops == std::vector<KilnEntity>{2},
              "test_ai_switch_stops_walker: 1 -> 0 stops DynamicPathWalker once");
        check(ai_switch_api(502, 2, 0) == KILN_OK && component_bytes[8] == 0 && walker_stops == std::vector<KilnEntity>{2},
              "test_ai_switch_stops_walker: second owner while already off does not disturb walker");
        check(ai_switch_api(501, 2, 1) == KILN_OK && component_bytes[8] == 0 && walker_stops == std::vector<KilnEntity>{2},
              "test_ai_switch_stops_walker: first release keeps AI off while second owner holds it");
        check(ai_switch_api(502, 2, 1) == KILN_OK && component_bytes[8] == 1 && walker_stops == std::vector<KilnEntity>{2},
              "test_ai_switch_stops_walker: last release restores AI without stopping walker");
        check(ai_switch_api(501, 2, 0) == KILN_OK && component_bytes[8] == 0 && walker_stops == std::vector<KilnEntity>({2, 2}),
              "test_ai_switch_stops_walker: disabling again after re-enable stops walker again");
        rules_release_owner(501);
        check(component_bytes[8] == 1 && walker_stops == std::vector<KilnEntity>({2, 2}),
              "test_ai_switch_stops_walker: owner release restores AI without stopping walker");
        component_bytes[8] = 0;
        check(ai_switch_api(503, 3, 0) == KILN_OK && walker_stops == std::vector<KilnEntity>({2, 2}),
              "test_ai_switch_stops_walker: already-off creature (0 -> 0) leaves walker untouched");
    }
    {
        // kiln: a creature a mod turned off belongs to its world. A pet held still in one save is entity 2; the player
        // loads another save, where id 2 is some other creature: it keeps its AI (no write of the old switch, ever), and
        // the old world's per-creature tracks go too. Also when only the world pointer changes.
        for (const bool by_event : {true, false}) {
            reset();
            allow_seh_io = true;
            g_off_enabled = 8;
            component_bytes[8] = 1;
            const bool off = ai_switch_api(501, 2, 0) == KILN_OK && component_bytes[8] == 0;
            g_tracks[2];  // a condition slot / phase track of the old world's creature 2
            if (by_event) {
                KilnWorldEvent stopping{};
                stopping.kind = KILN_WORLD_SERVER;
                stopping.event = KILN_WORLD_STOPPING;
                if (world_event) world_event(&stopping, nullptr);
            } else {
                the_world = 0x2000;
            }
            component_bytes[8] = 1;  // the next world's creature 2, AI on
            for (uint64_t i = 0; i < 3 * kGoneCheckSteps; ++i) rules_pre_work();
            check(off && component_bytes[8] == 1 && g_ai_off.empty() && g_tracks.empty(),
                  by_event ? "test_ai_off_world_change: a stopped world's AI switch is never written into the next world's creature"
                           : "test_ai_off_world_change: nor when only the world pointer changes");
            the_world = 0x1000;
            g_tracks.clear();
        }
    }
    for (const bool stopped : {true, false}) {
        reset();
        rules_pre_work();
        allow_seh_io = true;
        g_off_enabled = 8;
        ai_switch_api(501, 2, 0);
        rules_phase_set_api(2, 8);
        target_prefer_api(501, 2, 3, 60.f);
        target_forget_api(501, 2, 3);
        push_work(KILN_RULE_WORK_ACTION, 2, 1, 3);
        KilnWorldEvent ev{};
        ev.kind = KILN_WORLD_CLIENT;
        ev.event = KILN_WORLD_STOPPING;
        world_event(&ev, nullptr);
        check(rules_ai_off(2), "the client stopping leaves the host's AI alone");
        if (stopped) {
            ev.kind = KILN_WORLD_SERVER;
            world_event(&ev, nullptr);  // the next server reuses the address
        } else {
            the_world = 0x2000;
        }
        uint32_t phase = 0;
        rules_phase_get_api(2, &phase);
        check(!phase, "the first read in a new server world sees no old phase");
        // Another Pre subscriber runs before kiln.creatures.
        ai_switch_api(502, 4, 0);
        rules_phase_set_api(4, 9);
        target_prefer_api(502, 4, 5, 60.f);
        target_forget_api(502, 4, 5);
        rules_pre_work();
        check(!rules_ai_off(2) && rules_ai_off(4) && !g_tracks.count(2) && g_tracks.count(4) &&
                  g_prefer.size() == 1 && g_prefer.count(4) && g_forgets.size() == 1 && g_work.empty(),
              "only the new world's first-step orders survive, even without a stop");
        rules_release_owner(502);
        check(component_bytes[8] == 1, "unload restores the first-step switch");
    }
    kcr::rules_lifetime_unload(nullptr);
    kiln::gate::functions::bind(nullptr);
    g_gf.reset();
    std::printf("creatures prefer: %d passed, %d failed\n", passed, failed);
    return failed ? 1 : 0;
}
