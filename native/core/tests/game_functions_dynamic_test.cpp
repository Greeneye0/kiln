// SPDX-License-Identifier: MIT
// Unit and concurrency test for unified dynamic community game functions in GameFunctionsCore
// (native/core/src/services/game_functions_core.cpp + game_functions_dynamic_host.h).
#include "services/game_functions_core.h"
#include "services/game_functions_dynamic_host.h"
#include "nlohmann/json.hpp"

#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <set>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <unordered_map>
#include <vector>

using namespace kiln::gate;
using namespace kiln::gate::dynamic_host;

namespace {

std::atomic<int> g_checks{0};
std::atomic<int> g_failures{0};

void check(bool cond, const char* msg) {
    g_checks.fetch_add(1, std::memory_order_relaxed);
    if (!cond) {
        g_failures.fetch_add(1, std::memory_order_relaxed);
        std::fprintf(stderr, "FAIL: %s\n", msg);
    }
}

KilnStr ks(std::string_view s) noexcept { return KilnStr{s.data(), s.size()}; }

struct TestHostEnv {
    std::mutex mu;
    std::unordered_map<KilnOwner, std::string> names;
    std::set<KilnOwner> alive;
    std::set<KilnOwner> managed;
    std::set<KilnOwner> advanced;
    std::atomic<bool> on_server_tick{true};
    std::atomic<uint32_t> notify_count{0};
    std::atomic<uint32_t> fault_reports{0};
    uint32_t (*custom_id)(std::string_view) = nullptr;

    void add_owner(KilnOwner o, std::string name, bool is_managed, bool is_adv = true) {
        std::lock_guard l(mu);
        names[o] = std::move(name);
        alive.insert(o);
        if (is_managed) managed.insert(o);
        if (is_adv) advanced.insert(o);
    }

    void kill_owner(KilnOwner o) {
        std::lock_guard l(mu);
        alive.erase(o);
    }

    static std::string env_owner_name(void* ctx, KilnOwner o) {
        auto& e = *static_cast<TestHostEnv*>(ctx);
        std::lock_guard l(e.mu);
        auto it = e.names.find(o);
        return it != e.names.end() ? it->second : ("owner:" + std::to_string(o));
    }

    static bool env_owner_alive(void* ctx, KilnOwner o) {
        if (o == 0) return true;
        auto& e = *static_cast<TestHostEnv*>(ctx);
        std::lock_guard l(e.mu);
        return e.alive.count(o) != 0;
    }

    static bool env_owner_adv(void* ctx, KilnOwner o) {
        if (o == 0) return false;
        auto& e = *static_cast<TestHostEnv*>(ctx);
        std::lock_guard l(e.mu);
        return e.advanced.count(o) != 0;
    }

    static bool env_owner_managed(void* ctx, KilnOwner o) {
        auto& e = *static_cast<TestHostEnv*>(ctx);
        std::lock_guard l(e.mu);
        return e.managed.count(o) != 0;
    }

    static bool env_on_thread(void* ctx, uint32_t kind) {
        auto& e = *static_cast<TestHostEnv*>(ctx);
        if (kind == KILN_GF_THREAD_SERVER_TICK) return e.on_server_tick.load(std::memory_order_acquire);
        return true;
    }

    static void env_notify(void* ctx) {
        static_cast<TestHostEnv*>(ctx)->notify_count.fetch_add(1, std::memory_order_relaxed);
    }

    static void env_report_fault(void* ctx, const GameFunctionFault&) {
        static_cast<TestHostEnv*>(ctx)->fault_reports.fetch_add(1, std::memory_order_relaxed);
    }

    static uint32_t env_derive(void* ctx, std::string_view id) {
        auto& e = *static_cast<TestHostEnv*>(ctx);
        return e.custom_id ? e.custom_id(id) : GameFunctionsCore::derive_dynamic_stable_id(id);
    }

    static bool env_guarded_sub(void*, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user, volatile const bool*) {
        try {
            fn(call, user);
            return true;
        } catch (...) {
            return false;
        }
    }

    GameFunctionsEnv make_env(uint32_t side = KILN_SIDE_SERVER) {
        GameFunctionsEnv env{};
        env.side = side;
        env.owner_name = &env_owner_name;
        env.owner_alive = &env_owner_alive;
        env.owner_is_advanced_mod = &env_owner_adv;
        env.owner_is_managed_host = &env_owner_managed;
        env.on_thread = &env_on_thread;
        env.guarded_invoke_sub = &env_guarded_sub;
        env.notify_changed = &env_notify;
        env.report_fault = &env_report_fault;
        env.derive_dynamic_id_for_test = &env_derive;
        env.ctx = this;
        return env;
    }
};

// Minimal built-in catalog for coexistence & precedence tests.
constexpr functions_schema::FuncDesc kBuiltins[] = {
    {
        "combat.applyDamage",
        "Apply Damage",
        "combat/ApplyDamage",
        "combat.damage",
        0x00360001u,
        KILN_GF_SIDE_SERVER,
        KILN_GF_THREAD_SERVER_TICK,
        KILN_GF_STABILITY_ADVANCED,
        KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER | KILN_GF_MODE_OVERRIDE | KILN_GF_MODE_OBSERVE,
        2,
        0,
        KILN_SIG_S32,
        4,
        false,
        nullptr,
        0,
    },
};

struct SyntheticHostEntry {
    GameFunctionsCore* core = nullptr;
    uint32_t stable_id = 0;
    uint64_t generation = 0;
    std::atomic<uint32_t> calls{0};
    std::atomic<uint32_t> orig_calls{0};
    std::atomic<uint32_t> released{0};
    std::atomic<bool> retire_reentrantly{false};
    std::atomic<bool> seen_release_during_call{false};
    std::mutex mu;
    struct Sub {
        KilnHandle h;
        KilnOwner owner;
        uint32_t phase;
        int32_t priority;
        uint64_t seq;
        std::string owner_name;
        std::string label;
    };
    std::vector<Sub> subs;

    static KilnResult KILN_CALL on_sub(void* ctx, uint64_t gen, KilnHandle h, KilnOwner owner, uint32_t phase,
                                       int32_t prio, uint32_t, uint64_t seq, KilnStr owner_name,
                                       KilnStr label) noexcept {
        auto& self = *static_cast<SyntheticHostEntry*>(ctx);
        std::lock_guard l(self.mu);
        self.subs.push_back(Sub{
            h, owner, phase, prio, seq,
            std::string(owner_name.ptr, owner_name.len),
            std::string(label.ptr, label.len),
        });
        (void)gen;
        return KILN_OK;
    }

    static void KILN_CALL on_unsub(void* ctx, uint64_t, KilnHandle h) noexcept {
        auto& self = *static_cast<SyntheticHostEntry*>(ctx);
        std::lock_guard l(self.mu);
        self.subs.erase(std::remove_if(self.subs.begin(), self.subs.end(), [h](const Sub& s) { return s.h == h; }),
                        self.subs.end());
    }

    static KilnResult KILN_CALL orig_fn(void* ctx, KilnCallFrame* frame) noexcept {
        auto& self = *static_cast<SyntheticHostEntry*>(ctx);
        self.orig_calls.fetch_add(1, std::memory_order_relaxed);
        frame->rax = frame->gpr[0] * 2;
        return KILN_OK;
    }

    static KilnResult KILN_CALL call_fn(void* ctx, KilnOwner, uint32_t sid, uint64_t gen,
                                        KilnCallFrame* frame) noexcept {
        auto& self = *static_cast<SyntheticHostEntry*>(ctx);
        self.calls.fetch_add(1, std::memory_order_relaxed);
        if (self.retire_reentrantly.exchange(false)) {
            const KilnResult rc = self.core->retire_dynamic(sid, gen);
            check(rc == KILN_OK, "reentrant retire_dynamic succeeded");
            if (self.released.load(std::memory_order_acquire) != 0) {
                self.seen_release_during_call.store(true, std::memory_order_release);
            }
            frame->rax = frame->gpr[0] + 100;
            return KILN_OK;
        }
        std::vector<Sub> snap;
        {
            std::lock_guard l(self.mu);
            snap = self.subs;
        }
        KilnGameFuncCall call{};
        call.size = sizeof(call);
        call.func_id = sid;
        call.frame = frame;

        bool cancelled = false;
        for (const auto& s : snap) {
            if (s.phase != KILN_GF_PHASE_BEFORE) continue;
            KilnDynamicInvokeOut out{sizeof(out), 0, 0, 0};
            const KilnResult rc = self.core->invoke_dynamic_sub(sid, gen, s.h, &call, nullptr, nullptr, &out);
            if (rc == KILN_OK && !out.faulted && (call.flags & KILN_GF_CALL_CANCELLED) != 0) {
                cancelled = true;
                break;
            }
        }
        if (!cancelled) {
            const Sub* winner = nullptr;
            for (const auto& s : snap) {
                if (s.phase == KILN_GF_PHASE_OVERRIDE) winner = &s;
            }
            if (winner) {
                call.flags |= KILN_GF_CALL_OVERRIDDEN;
                KilnDynamicInvokeOut out{sizeof(out), 0, 0, 0};
                const KilnResult rc = self.core->invoke_dynamic_sub(sid, gen, winner->h, &call, &orig_fn, &self, &out);
                if (rc != KILN_OK || out.faulted) {
                    if (!out.orig_called) (void)orig_fn(&self, frame);
                }
            } else {
                (void)orig_fn(&self, frame);
            }
        }
        for (const auto& s : snap) {
            if (s.phase != KILN_GF_PHASE_AFTER) continue;
            KilnDynamicInvokeOut out{sizeof(out), 0, 0, 0};
            (void)self.core->invoke_dynamic_sub(sid, gen, s.h, &call, nullptr, nullptr, &out);
        }
        return KILN_OK;
    }

    static void KILN_CALL release_fn(void* ctx) noexcept {
        static_cast<SyntheticHostEntry*>(ctx)->released.fetch_add(1, std::memory_order_release);
    }
};

KilnDynamicGameFuncDesc make_desc(SyntheticHostEntry& host, KilnOwner provider_owner, std::string_view id,
                                  std::string_view owner_id, uint32_t modes, uint32_t flags = KILN_GF_DYN_NATIVE_CALLABLE,
                                  uint32_t argc = 1) {
    KilnDynamicGameFuncDesc d{};
    d.size = sizeof(d);
    d.side = KILN_GF_SIDE_SERVER;
    d.thread = KILN_GF_THREAD_SERVER_TICK;
    d.modes = modes;
    d.state = KILN_GF_STATE_RESOLVED;
    d.flags = flags;
    d.arg_count = argc;
    d.stack_args = argc > 4 ? (argc - 4) : 0;
    d.provider_owner = provider_owner;
    d.id = ks(id);
    d.owner_id = ks(owner_id);
    d.display_name = ks("");
    d.version = ks("1.0.0");
    d.host_ctx = &host;
    d.call_fn = &SyntheticHostEntry::call_fn;
    d.on_sub = &SyntheticHostEntry::on_sub;
    d.on_unsub = &SyntheticHostEntry::on_unsub;
    d.release_fn = &SyntheticHostEntry::release_fn;
    return d;
}

void test_deterministic_ids_and_validation() {
    const uint32_t id1 = GameFunctionsCore::derive_dynamic_stable_id("orchard:api.harvest");
    const uint32_t id2 = GameFunctionsCore::derive_dynamic_stable_id("orchard:api.harvest");
    const uint32_t id3 = GameFunctionsCore::derive_dynamic_stable_id("orchard:api.prune");
    check(id1 == id2, "deterministic stable_id is repeatable");
    check(id1 >= KILN_GF_DYNAMIC_ID_MIN && id1 <= KILN_GF_DYNAMIC_ID_MAX, "stable_id in reserved dynamic range");
    check(id1 != id3, "distinct IDs produce distinct stable_ids");
    check(GameFunctionsCore::derive_dynamic_stable_id("") == 0, "empty id derives 0");

    TestHostEnv henv;
    henv.add_owner(10, "mod:orchard", /*is_managed=*/true);
    henv.add_owner(11, "mod:orchard", /*is_managed=*/false);  // native spoof!
    henv.add_owner(12, "mod:bakery", /*is_managed=*/true);
    henv.add_owner(13, "mod:kiln", /*is_managed=*/true);
    henv.add_owner(14, "mod:kiln.fake", /*is_managed=*/true);
    henv.add_owner(15, "mod:dead", /*is_managed=*/true);
    henv.kill_owner(15);

    GameFunctionsCore core(henv.make_env(), kBuiltins, 1);
    SyntheticHostEntry h{};
    h.core = &core;
    KilnDynamicPublishOut out{sizeof(out), 0, 0};
    constexpr uint32_t all_modes =
        KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER | KILN_GF_MODE_CANCEL | KILN_GF_MODE_OVERRIDE |
        KILN_GF_MODE_OBSERVE;

    // Non-managed-host owner rejected
    auto d = make_desc(h, 11, "orchard:api.harvest", "orchard", all_modes);
    check(core.publish_dynamic(&d, &out) == KILN_ERR_INVALID_ARGUMENT, "non-managed-host owner rejected");

    // Wrong owner name for provider_owner rejected
    d = make_desc(h, 12, "orchard:api.harvest", "orchard", all_modes);
    check(core.publish_dynamic(&d, &out) == KILN_ERR_INVALID_ARGUMENT, "mismatched owner name rejected");

    // Dead owner rejected
    d = make_desc(h, 15, "dead:api.harvest", "dead", all_modes);
    check(core.publish_dynamic(&d, &out) == KILN_ERR_REVOKED, "dead provider owner rejected");

    // Reserved names rejected
    d = make_desc(h, 13, "kiln:api.spoof", "kiln", all_modes);
    check(core.publish_dynamic(&d, &out) == KILN_ERR_INVALID_ARGUMENT, "reserved owner 'kiln' rejected");
    d = make_desc(h, 14, "kiln.fake:api.spoof", "kiln.fake", all_modes);
    check(core.publish_dynamic(&d, &out) == KILN_ERR_INVALID_ARGUMENT, "reserved prefix 'kiln.' rejected");

    // Cancel without before rejected
    d = make_desc(h, 10, "orchard:api.badCancel", "orchard", KILN_GF_MODE_CALL | KILN_GF_MODE_CANCEL);
    check(core.publish_dynamic(&d, &out) == KILN_ERR_INVALID_ARGUMENT, "cancel without before rejected");

    // Built-in ID collision rejected
    d = make_desc(h, 10, "combat.applyDamage", "orchard", all_modes);
    check(core.publish_dynamic(&d, &out) == KILN_ERR_INVALID_ARGUMENT, "built-in id collision rejected");

    // Double colon / whitespace rejected
    d = make_desc(h, 10, "orchard:api:bad", "orchard", all_modes);
    check(core.publish_dynamic(&d, &out) == KILN_ERR_INVALID_ARGUMENT, "extra colon rejected");
    d = make_desc(h, 10, "orchard:api bad", "orchard", all_modes);
    check(core.publish_dynamic(&d, &out) == KILN_ERR_INVALID_ARGUMENT, "whitespace in id rejected");

    // Invalid stack_args for native_callable rejected
    d = make_desc(h, 10, "orchard:api.badStack", "orchard", all_modes, KILN_GF_DYN_NATIVE_CALLABLE, 6);
    d.stack_args = 0;  // must be 2
    check(core.publish_dynamic(&d, &out) == KILN_ERR_INVALID_ARGUMENT, "wrong stack_args rejected");

    // No failed publish ever called release_fn
    check(h.released.load() == 0, "failed publishes never invoke release_fn");

    // Valid publish succeeds
    d = make_desc(h, 10, "orchard:api.harvest", "orchard", all_modes);
    check(core.publish_dynamic(&d, &out) == KILN_OK, "valid dynamic publish succeeds");
    check(out.stable_id == id1 && out.generation == 1, "publish returns deterministic stable_id and gen=1");

    // Duplicate live publish rejected
    KilnDynamicPublishOut out2{sizeof(out2), 0, 0};
    check(core.publish_dynamic(&d, &out2) == KILN_ERR_INVALID_ARGUMENT, "duplicate live canonical id rejected");

    // Single count, built-in + dynamic
    check(core.count() == 2u, "count() == built-in + dynamic");

    // Built-in untouched, dynamic flagged properly
    KilnGameFuncInfo bi{};
    bi.size = sizeof(bi);
    check(core.at(0, &bi) == KILN_OK && bi.flags == 0 && std::string_view(bi.id) == "combat.applyDamage",
          "built-in at(0) untouched");
    KilnGameFuncInfo di{};
    di.size = sizeof(di);
    check(core.at(1, &di) == KILN_OK && di.stable_id == id1 &&
              di.flags == (KILN_GF_INFO_DYNAMIC | KILN_GF_INFO_NATIVE_CALLABLE) &&
              di.address == 0 && di.rva == 0 && di.tap_count == 0 && di.symbol[0] == '\0' &&
              std::string_view(di.id) == "orchard:api.harvest",
          "dynamic entry at(1) has dynamic+native_callable flags and zero address/taps/symbol");
    check(core.address(id1) == 0, "address() returns 0 for dynamic entry");
    check(core.state(id1) == KILN_GF_STATE_RESOLVED, "state() returns RESOLVED for dynamic entry");

    // Bypass flags, fakes, invoke_hook_for_test, taps refused visibly
    KilnCallFrame frame{};
    void* wrapped_orig = nullptr;
    check(core.wrap(10, id1, nullptr, reinterpret_cast<void*>(&frame), &wrapped_orig, nullptr) == KILN_GF_ERR_MODE_DENIED &&
              wrapped_orig == nullptr,
          "wrap refused on dynamic entry (a managed delegate has no game code to link)");
    check(core.call_ex(10, id1, &frame, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_GF_ERR_MODE_DENIED,
          "call_ex BYPASS_ALL refused on dynamic entry");
    check(core.call_ex(10, id1, &frame, 0, KILN_GF_CALL_EX_DOWNSTREAM) == KILN_GF_ERR_MODE_DENIED,
          "call_ex DOWNSTREAM refused on dynamic entry");
    uintptr_t target = 1234;
    check(core.prepare_call(10, id1, 0, KILN_GF_CALL_EX_BYPASS_ALL, &target) == KILN_GF_ERR_MODE_DENIED && target == 0,
          "prepare_call BYPASS_ALL refused");
    check(core.prepare_call(10, id1, 0, 0, &target) == KILN_GF_ERR_USE_SLOW_CALL && target == 0,
          "prepare_call flags=0 returns USE_SLOW_CALL with zero target");
    KilnHandle fake_h = 0;
    auto dummy_fake = [](KilnCallFrame*, void*) -> KilnResult { return KILN_OK; };
    check(core.set_fake(id1, dummy_fake, nullptr, &fake_h) == KILN_GF_ERR_MODE_DENIED,
          "set_fake refused on dynamic entry");
    check(core.invoke_hook_for_test(id1, &frame, 0) == KILN_GF_ERR_MODE_DENIED,
          "invoke_hook_for_test refused on dynamic entry");
    KilnGameFuncTapInfo ti{};
    ti.size = sizeof(ti);
    check(core.tap_info(id1, 0, &ti) == KILN_ERR_NOT_FOUND, "tap_info returns NOT_FOUND on dynamic entry");
    check(core.find_by_symbol(ks("orchard:api.harvest"), &di) == KILN_ERR_NOT_FOUND,
          "find_by_symbol never matches dynamic entry");

    // Retire releases once
    check(core.retire_dynamic(id1, out.generation) == KILN_OK, "retire_dynamic succeeds");
    check(h.released.load() == 1, "release_fn invoked once on retire");
    check(core.count() == 1u, "count returns to 1 after retire");
    check(core.state(id1) == KILN_GF_STATE_UNRESOLVED, "state returns UNRESOLVED after retire");
    check(core.retire_dynamic(id1, out.generation) == KILN_ERR_NOT_FOUND, "stale retire returns NOT_FOUND");
}

void test_long_ids_and_prefix_collision_guard() {
    TestHostEnv henv;
    henv.add_owner(10, "mod:orchard", true);
    GameFunctionsCore core(henv.make_env(), kBuiltins, 1);

    const std::string prefix = "orchard:api." + std::string(90, 'x');  // 102 bytes (> 95)
    const std::string long_a = prefix + ".alpha";
    const std::string long_b = prefix + ".beta";
    const std::string trunc95 = long_a.substr(0, 95);

    SyntheticHostEntry ha{}, hb{};
    ha.core = &core;
    hb.core = &core;
    KilnDynamicPublishOut oa{sizeof(oa), 0, 0}, ob{sizeof(ob), 0, 0};
    auto da = make_desc(ha, 10, long_a, "orchard", KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE);
    auto db = make_desc(hb, 10, long_b, "orchard", KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE);
    check(core.publish_dynamic(&da, &oa) == KILN_OK, "long_a (>95B) publishes");
    check(core.publish_dynamic(&db, &ob) == KILN_OK, "long_b (>95B, same 95B prefix) publishes");
    check(oa.stable_id != ob.stable_id, "same-prefix long IDs get distinct stable_ids");

    KilnGameFuncInfo info{};
    info.size = sizeof(info);
    // 95-byte truncated prefix must NOT match either entry
    check(core.find(ks(trunc95), &info) == KILN_ERR_NOT_FOUND, "95-byte truncated prefix does not match");

    check(core.find(ks(long_a), &info) == KILN_OK, "find matches full long_a");
    check(info.stable_id == oa.stable_id, "long_a info stable_id matches");
    check((info.flags & KILN_GF_INFO_ID_OMITTED) != 0 && info.id[0] == '\0',
          "long_a sets ID_OMITTED and leaves v1 id[96] empty (never truncated)");

    check(core.find(ks(long_b), &info) == KILN_OK && info.stable_id == ob.stable_id &&
              (info.flags & KILN_GF_INFO_ID_OMITTED) != 0 && info.id[0] == '\0',
          "long_b sets ID_OMITTED and never collides with long_a");

    // Length-aware host route exposes full untruncated ID
    char small_buf[16]{};
    size_t full_len = 0;
    check(core.read_entry_text(oa.stable_id, KILN_GF_TEXT_ID, small_buf, sizeof(small_buf), &full_len) ==
              KILN_ERR_BUFFER_TOO_SMALL &&
              full_len == long_a.size(),
          "read_entry_text reports exact full length on small buffer");
    std::string out_id(full_len + 1, '\0');
    check(core.read_entry_text(oa.stable_id, KILN_GF_TEXT_ID, out_id.data(), out_id.size(), &full_len) == KILN_OK &&
              std::string_view(out_id.data(), full_len) == long_a,
          "read_entry_text returns full untruncated long_a");

    // report_json carries full untruncated IDs
    const auto j = nlohmann::json::parse(core.report_json_string());
    bool saw_a = false, saw_b = false;
    for (const auto& f : j["functions"]) {
        if (f["id"] == long_a) saw_a = true;
        if (f["id"] == long_b) saw_b = true;
    }
    check(saw_a && saw_b, "report_json exposes both full >95B IDs without truncation");

    check(core.retire_dynamic(oa.stable_id, oa.generation) == KILN_OK, "retire long_a");
    check(core.retire_dynamic(ob.stable_id, ob.generation) == KILN_OK, "retire long_b");
}

void test_collision_retention_and_reload() {
    TestHostEnv henv;
    henv.add_owner(10, "mod:orchard", true);
    henv.custom_id = [](std::string_view id) -> uint32_t {
        if (id == "orchard:api.one" || id == "orchard:api.two") return 0x81234567u;
        return GameFunctionsCore::derive_dynamic_stable_id(id);
    };
    GameFunctionsCore core(henv.make_env(), kBuiltins, 1);

    SyntheticHostEntry h1{}, h2{}, h3{};
    h1.core = h2.core = h3.core = &core;
    KilnDynamicPublishOut o1{sizeof(o1), 0, 0}, o2{sizeof(o2), 0, 0}, o3{sizeof(o3), 0, 0};
    auto d1 = make_desc(h1, 10, "orchard:api.one", "orchard", KILN_GF_MODE_CALL);
    auto d2 = make_desc(h2, 10, "orchard:api.two", "orchard", KILN_GF_MODE_CALL);
    check(core.publish_dynamic(&d1, &o1) == KILN_OK && o1.stable_id == 0x81234567u, "publish api.one");
    check(core.publish_dynamic(&d2, &o2) == KILN_ERR_INVALID_ARGUMENT, "live hash collision rejected");
    check(h2.released.load() == 0, "rejected collision never calls release_fn");

    check(core.retire_dynamic(o1.stable_id, o1.generation) == KILN_OK, "retire api.one");
    check(h1.released.load() == 1, "retired api.one calls release_fn");

    // Collision check MUST remain retained after retirement!
    check(core.publish_dynamic(&d2, &o2) == KILN_ERR_INVALID_ARGUMENT,
          "post-retirement hash collision with different canonical id is still rejected");

    // Reloading the EXACT same canonical ID succeeds with same stable_id and fresh generation
    auto d3 = make_desc(h3, 10, "orchard:api.one", "orchard", KILN_GF_MODE_CALL);
    check(core.publish_dynamic(&d3, &o3) == KILN_OK && o3.stable_id == 0x81234567u && o3.generation > o1.generation,
          "reload of same canonical id preserves stable_id with fresh generation");

    // Stale generation calls fail safely
    KilnDynamicSyncDesc sync{sizeof(sync), KILN_GF_STATE_HOOKED, 1, 0, 0, 0, nullptr, nullptr};
    check(core.sync_dynamic(o1.stable_id, o1.generation, &sync) == KILN_ERR_NOT_FOUND,
          "stale generation sync_dynamic rejected");
    check(core.freeze_dynamic(o1.stable_id, o1.generation, KILN_GF_STATE_UNAVAILABLE) == KILN_ERR_NOT_FOUND,
          "stale generation freeze_dynamic rejected");

    check(core.retire_dynamic(o3.stable_id, o3.generation) == KILN_OK, "retire reloaded api.one");
    check(h3.released.load() == 1, "reloaded api.one release_fn fired");
}

void test_incompatible_shape_and_native_dispatch_and_faults() {
    TestHostEnv henv;
    henv.add_owner(10, "mod:orchard", true);
    henv.add_owner(20, "mod:subA", true);
    henv.add_owner(21, "mod:subB", true);
    GameFunctionsCore core(henv.make_env(), kBuiltins, 1);

    // 1. Non-native-callable (rich contract, flags=0) refuses raw call/subscribe visibly
    SyntheticHostEntry rich{};
    rich.core = &core;
    KilnDynamicPublishOut orich{sizeof(orich), 0, 0};
    auto drich = make_desc(rich, 10, "orchard:api.rich", "orchard", KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE, 0, 0);
    check(core.publish_dynamic(&drich, &orich) == KILN_OK, "non-native-callable dynamic entry publishes");
    KilnCallFrame frame{};
    check(core.call(20, orich.stable_id, &frame) == KILN_GF_ERR_INCOMPATIBLE_SIGNATURE,
          "raw call on rich contract returns INCOMPATIBLE_SIGNATURE");
    uintptr_t dummy_target = 0;
    check(core.prepare_call(20, orich.stable_id, 0, 0, &dummy_target) == KILN_GF_ERR_INCOMPATIBLE_SIGNATURE,
          "prepare_call on rich contract returns INCOMPATIBLE_SIGNATURE");
    KilnGameFuncSubDesc sd{};
    sd.size = sizeof(sd);
    sd.func_id = orich.stable_id;
    sd.phase = KILN_GF_PHASE_BEFORE;
    KilnHandle sh = 0;
    auto noop_cb = [](KilnGameFuncCall*, void*) {};
    check(core.subscribe(20, &sd, noop_cb, nullptr, &sh) == KILN_GF_ERR_INCOMPATIBLE_SIGNATURE,
          "subscribe on rich contract returns INCOMPATIBLE_SIGNATURE");

    // 2. Native-callable entry: subscribe, call, call_original (once-only), fault + on_disabled before destroy_user
    SyntheticHostEntry nat{};
    nat.core = &core;
    KilnDynamicPublishOut onat{sizeof(onat), 0, 0};
    auto dnat = make_desc(nat, 10, "orchard:api.harvest", "orchard",
                          KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER | KILN_GF_MODE_OVERRIDE);
    check(core.publish_dynamic(&dnat, &onat) == KILN_OK, "native-callable entry publishes");
    nat.stable_id = onat.stable_id;
    nat.generation = onat.generation;

    // Override calls call_original twice -> original runs once, return is doubled+7
    struct OvCtx {
        GameFunctionsCore* core;
        int runs = 0;
        int destroyed = 0;
    } ov_ctx{&core, 0, 0};
    auto ov_cb = [](KilnGameFuncCall* c, void* u) {
        auto* ctx = static_cast<OvCtx*>(u);
        ++ctx->runs;
        c->frame->gpr[0] += 1;  // 5 -> 6
        check(ctx->core->call_original(c) == KILN_OK, "first call_original returns OK");
        check((c->flags & KILN_GF_CALL_ORIG_CALLED) != 0, "ORIG_CALLED flag set");
        const uint64_t r1 = c->frame->rax;
        // Second call_original must NOT invoke original a second time!
        check(ctx->core->call_original(c) == KILN_OK, "second call_original is idempotent");
        c->frame->rax = r1 + 7;
    };
    auto ov_destroy = [](void* u) { ++static_cast<OvCtx*>(u)->destroyed; };

    KilnGameFuncSubDesc ov_desc{};
    ov_desc.size = sizeof(ov_desc);
    ov_desc.func_id = onat.stable_id;
    ov_desc.phase = KILN_GF_PHASE_OVERRIDE;
    ov_desc.destroy_user = ov_destroy;
    KilnHandle hov = 0;
    check(core.subscribe(20, &ov_desc, ov_cb, &ov_ctx, &hov) == KILN_OK && hov != 0,
          "subscribe override on dynamic entry");

    frame = {};
    frame.gpr[0] = 5;
    check(core.call(21, onat.stable_id, &frame) == KILN_OK, "call dynamic entry succeeds");
    check(frame.rax == 19, "override wrapped original: (5+1)*2 + 7 = 19");
    check(nat.orig_calls.load() == 1, "original ran exactly once despite double call_original");
    check(core.suspend_owner(20) == 1, "reload also pauses subscriptions to a dynamic provider");
    frame = {};
    frame.gpr[0] = 5;
    check(core.call(21, onat.stable_id, &frame) == KILN_OK && frame.rax == 10 && ov_ctx.runs == 1,
          "a paused dynamic override is never entered during candidate startup");
    check(core.resume_owner(20) == 1 && ov_ctx.destroyed == 0, "rollback restores the original dynamic handle");
    frame = {};
    frame.gpr[0] = 5;
    check(core.call(21, onat.stable_id, &frame) == KILN_OK && frame.rax == 19 && ov_ctx.runs == 2,
          "the restored dynamic override runs once");

    // Faulting Before subscriber + sibling After subscriber of same owner (21):
    // both get disabled, on_disabled fires BEFORE destroy_user, owner 20 stays active!
    struct FaultCtx {
        std::vector<std::string>* log;
        const char* tag;
    };
    std::vector<std::string> ev_log;
    FaultCtx f_before{&ev_log, "before"};
    FaultCtx f_after{&ev_log, "after"};
    auto fault_cb = [](KilnGameFuncCall*, void*) { throw std::runtime_error("boom"); };
    auto on_dis = [](KilnHandle, void* u) {
        auto* fc = static_cast<FaultCtx*>(u);
        fc->log->push_back(std::string("disabled:") + fc->tag);
    };
    auto on_des = [](void* u) {
        auto* fc = static_cast<FaultCtx*>(u);
        fc->log->push_back(std::string("destroy:") + fc->tag);
    };

    KilnGameFuncSubDesc fd1{};
    fd1.size = sizeof(fd1);
    fd1.func_id = onat.stable_id;
    fd1.phase = KILN_GF_PHASE_BEFORE;
    fd1.destroy_user = on_des;
    fd1.on_disabled = on_dis;
    KilnHandle hf1 = 0, hf2 = 0;
    check(core.subscribe(21, &fd1, fault_cb, &f_before, &hf1) == KILN_OK, "subscribe faulting before");

    KilnGameFuncSubDesc fd2 = fd1;
    fd2.phase = KILN_GF_PHASE_AFTER;
    check(core.subscribe(21, &fd2, noop_cb, &f_after, &hf2) == KILN_OK, "subscribe sibling after");

    frame = {};
    frame.gpr[0] = 4;
    check(core.call(20, onat.stable_id, &frame) == KILN_OK, "call continues past faulting before");
    check(frame.rax == 17, "other owner's override still ran: (4+1)*2 + 7 = 17");
    check(henv.fault_reports.load() == 1, "report_fault fired once");
    check(ev_log.size() == 4, "both disabled and destroy ran for faulted pair");
    if (ev_log.size() == 4) {
        check(ev_log[0].starts_with("disabled:") && ev_log[1].starts_with("disabled:") &&
                  ev_log[2].starts_with("destroy:") && ev_log[3].starts_with("destroy:"),
              "on_disabled ran BEFORE destroy_user");
    }

    // Revoke subscriber owner 20 removes override and calls destroy_user
    check(core.revoke_owner(20) == 1u, "revoke_owner removes dynamic subscriber");
    check(ov_ctx.destroyed == 1, "destroy_user called on revoke_owner");

    // Re-entrant retire inside call_fn must NOT deadlock or release before call returns
    nat.retire_reentrantly.store(true);
    frame = {};
    frame.gpr[0] = 7;
    check(core.call(21, onat.stable_id, &frame) == KILN_OK && frame.rax == 107,
          "re-entrant retire during call returns cleanly");
    check(!nat.seen_release_during_call.load(), "release_fn did NOT fire while call was still in flight");
    check(nat.released.load() == 1, "release_fn fired immediately after in-flight call returned");

    // Revoke provider owner retires remaining rich entry
    check(core.count() == 2u, "rich entry still live before provider revoke");
    (void)core.revoke_owner(10);
    check(core.count() == 1u, "revoke_owner(provider) retired remaining dynamic entry");
    check(rich.released.load() == 1, "provider revoke fired release_fn");
}

void test_concurrent_drain_tsan() {
    TestHostEnv henv;
    henv.add_owner(10, "mod:orchard", true);
    henv.add_owner(20, "mod:caller", true);
    GameFunctionsCore core(henv.make_env(), kBuiltins, 1);

    const uint32_t sid = GameFunctionsCore::derive_dynamic_stable_id("orchard:api.stress");
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> published{0};
    std::atomic<uint64_t> released_total{0};

    struct StressCtx {
        std::atomic<uint64_t>* released;
        static KilnResult KILN_CALL call(void*, KilnOwner, uint32_t, uint64_t, KilnCallFrame* f) noexcept {
            f->rax = f->gpr[0] + 1;
            return KILN_OK;
        }
        static KilnResult KILN_CALL on_sub(void*, uint64_t, KilnHandle, KilnOwner, uint32_t, int32_t, uint32_t,
                                           uint64_t, KilnStr, KilnStr) noexcept {
            return KILN_OK;
        }
        static void KILN_CALL on_unsub(void*, uint64_t, KilnHandle) noexcept {}
        static void KILN_CALL release(void* p) noexcept {
            auto* s = static_cast<StressCtx*>(p);
            s->released->fetch_add(1, std::memory_order_release);
            delete s;
        }
    };

    std::vector<std::thread> readers;
    for (int r = 0; r < 3; ++r) {
        readers.emplace_back([&] {
            while (!stop.load(std::memory_order_acquire)) {
                KilnCallFrame f{};
                f.gpr[0] = 41;
                const KilnResult rc = core.call(20, sid, &f);
                if (rc == KILN_OK) check(f.rax == 42, "concurrent call returned valid reply");
                KilnGameFuncInfo info{};
                info.size = sizeof(info);
                (void)core.find(ks("orchard:api.stress"), &info);
                (void)core.info(sid, &info);
                (void)core.state(sid);
                KilnGameFuncSubDesc sd{};
                sd.size = sizeof(sd);
                sd.func_id = sid;
                sd.phase = KILN_GF_PHASE_OBSERVE;
                KilnHandle h = 0;
                if (core.subscribe(20, &sd, [](KilnGameFuncCall*, void*) {}, nullptr, &h) == KILN_OK) {
                    (void)core.unsubscribe(h);
                }
            }
        });
    }

    for (int i = 0; i < 60; ++i) {
        auto* ctx = new StressCtx{&released_total};
        KilnDynamicGameFuncDesc d{};
        d.size = sizeof(d);
        d.side = KILN_GF_SIDE_SERVER;
        d.thread = KILN_GF_THREAD_SERVER_TICK;
        d.modes = KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE;
        d.state = KILN_GF_STATE_RESOLVED;
        d.flags = KILN_GF_DYN_NATIVE_CALLABLE;
        d.arg_count = 1;
        d.stack_args = 0;
        d.provider_owner = 10;
        d.id = ks("orchard:api.stress");
        d.owner_id = ks("orchard");
        d.display_name = ks("Stress");
        d.version = ks("1.0.0");
        d.host_ctx = ctx;
        d.call_fn = &StressCtx::call;
        d.on_sub = &StressCtx::on_sub;
        d.on_unsub = &StressCtx::on_unsub;
        d.release_fn = &StressCtx::release;

        KilnDynamicPublishOut out{sizeof(out), 0, 0};
        if (core.publish_dynamic(&d, &out) == KILN_OK) {
            published.fetch_add(1, std::memory_order_relaxed);
            KilnDynamicSyncDesc sync{sizeof(sync), KILN_GF_STATE_HOOKED, 1, 0, 0, 0, nullptr, nullptr};
            (void)core.sync_dynamic(out.stable_id, out.generation, &sync);
            std::this_thread::yield();
            (void)core.freeze_dynamic(out.stable_id, out.generation, KILN_GF_STATE_UNAVAILABLE);
            (void)core.retire_dynamic(out.stable_id, out.generation);
        } else {
            delete ctx;
        }
    }

    stop.store(true, std::memory_order_release);
    for (auto& t : readers) t.join();
    check(published.load() == 60, "all 60 publish/retire cycles succeeded");
    check(released_total.load() == published.load(), "every retired entry freed exactly once after concurrent drain");
}

void test_dynamic_host_bridge_table() {
    TestHostEnv henv;
    henv.add_owner(10, "mod:orchard", /*is_managed=*/true);
    henv.add_owner(11, "mod:orchard", /*is_managed=*/false);
    GameFunctionsCore core(henv.make_env(), kBuiltins, 1);

    static TestHostEnv* s_env = nullptr;
    s_env = &henv;
    Bridge bridge(core, [](KilnOwner o) { return TestHostEnv::env_owner_managed(s_env, o); });
    const KilnGameFunctionsHostApi& tbl = bridge.table;
    check(tbl.header.size == sizeof(KilnGameFunctionsHostApi) && tbl.header.version == KILN_GAME_FUNCTIONS_HOST_VERSION,
          "dynamic host bridge table header matches v1");
    check(tbl.derive_stable_id(tbl.context, ks("orchard:api.bridge")) ==
              GameFunctionsCore::derive_dynamic_stable_id("orchard:api.bridge"),
          "bridge derive_stable_id matches core helper");

    SyntheticHostEntry h{};
    h.core = &core;
    KilnDynamicPublishOut out{sizeof(out), 0, 0};
    auto bad = make_desc(h, 11, "orchard:api.bridge", "orchard", KILN_GF_MODE_CALL);
    check(tbl.publish_dynamic(tbl.context, &bad, &out) == KILN_ERR_INVALID_ARGUMENT,
          "bridge rejects non-managed-host owner");

    auto good = make_desc(h, 10, "orchard:api.bridge", "orchard", KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE);
    check(tbl.publish_dynamic(tbl.context, &good, &out) == KILN_OK && out.stable_id >= KILN_GF_DYNAMIC_ID_MIN,
          "bridge publishes dynamic entry");
    char buf[64]{};
    size_t len = 0;
    check(tbl.read_entry_text(tbl.context, out.stable_id, KILN_GF_TEXT_OWNER, buf, sizeof(buf), &len) == KILN_OK &&
              std::string_view(buf, len) == "orchard",
          "bridge read_entry_text reads owner");
    check(tbl.read_entry_text(tbl.context, out.stable_id, KILN_GF_TEXT_VERSION, buf, sizeof(buf), &len) == KILN_OK &&
              std::string_view(buf, len) == "1.0.0",
          "bridge read_entry_text reads version");
    tbl.record_dynamic_call(tbl.context, out.stable_id, out.generation, 0);
    check(tbl.retire_dynamic(tbl.context, out.stable_id, out.generation) == KILN_OK, "bridge retires entry");
    check(h.released.load() == 1, "bridge retire invokes release_fn once");
}

}  // namespace

int main() {
    test_deterministic_ids_and_validation();
    test_long_ids_and_prefix_collision_guard();
    test_collision_retention_and_reload();
    test_incompatible_shape_and_native_dispatch_and_faults();
    test_dynamic_host_bridge_table();
    test_concurrent_drain_tsan();
    const int checks = g_checks.load();
    const int failures = g_failures.load();
    std::printf("game_functions_dynamic_test: %d checks, %d failures\n", checks, failures);
    return failures == 0 ? 0 : 1;
}
