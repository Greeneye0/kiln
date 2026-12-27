// SPDX-License-Identifier: MIT
// Host test suite for kiln.gate.functions portable core multiplexer (services/game_functions_core.cpp),
// generated C++20 typed bindings (abi/game_functions.g.h), and compat_overlaps.cpp gameFunction propagation.
// Built and run under both ASan+UBSan and TSan by tests/test-gate-functions.sh.
#include <algorithm>
#include <atomic>
#include <chrono>
#include <climits>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <utility>
#include <vector>

#include "compat.h"
#include "game_functions.g.h"
#include "nlohmann/json.hpp"
#include "services/game_functions_core.h"
#include "services/game_functions_link.h"
#include "services/game_functions_use_log.h"
#include "services/hooks_timing.h"

// Minimal portable stubs for compat_rules.h symbols referenced by compat_overlaps.cpp outside compute_overlaps().
namespace kiln::compat {
bool glob_match(std::string_view, std::string_view) { return false; }
bool present(const Matcher&, const Facts&) { return false; }
std::string matcher_text(const Matcher&) { return {}; }
}  // namespace kiln::compat

namespace {

struct TsanPayload {
    static constexpr uint64_t kAlive = 0xA11CE5A11CE5ULL;
    static constexpr uint64_t kDead = 0xDEADDEADDEADULL;
    std::atomic<uint64_t> magic{kAlive};
    std::atomic<int>* dtor_counter = nullptr;
};

using namespace kiln::gate;
using namespace kiln::gate::functions_schema;
using json = nlohmann::json;
using ojson = nlohmann::ordered_json;

std::atomic<int> g_pass{0};
std::atomic<int> g_fail{0};
std::mutex g_log_mu;

void check(bool ok, const std::string& what) {
    if (ok) {
        g_pass.fetch_add(1, std::memory_order_relaxed);
    } else {
        g_fail.fetch_add(1, std::memory_order_relaxed);
        std::lock_guard l(g_log_mu);
        std::printf("FAIL: %s\n", what.c_str());
    }
}

struct MockHost {
    uint32_t side = KILN_SIDE_CLIENT;
    uintptr_t image_base = 0x140000000ull;
    size_t image_size = 0x10000000u;

    std::mutex mu;
    std::map<std::string, uintptr_t> symbols;
    std::map<std::string, bool> features;
    std::map<uint32_t, bool> threads;
    std::map<KilnOwner, std::string> owner_names;
    std::set<KilnOwner> revoked_owners;
    std::set<KilnOwner> advanced_mod_owners;

    int entry_hook_installs = 0;
    int tap_hook_installs = 0;
    bool fail_entry_install = false;
    bool fail_tap_install = false;
    KilnResult entry_install_rc = KILN_OK;
    KilnResult tap_install_rc = KILN_OK;
    KilnHandle next_hook_handle = 1000;
    std::map<uint32_t, std::pair<KilnTypedFn, void*>> installed_entry_trampolines;
    std::map<std::pair<uint32_t, uint32_t>, std::pair<KilnMidFn, void*>> installed_tap_trampolines;
    std::map<KilnHandle, uintptr_t> link_callers;
    std::map<KilnHandle, uintptr_t> link_continuations;
    std::vector<std::pair<KilnHandle, uintptr_t>> caller_exchanges;  // (link, value set), in order
    std::map<uintptr_t, size_t> patch_lens;                          // env.patch_len answers (absent: 0)
    std::vector<bool> tap_checked_flags;
    bool continuation_links = false;  // env.continuation_has_links: other links run behind the entry continuation
    bool throw_on_resolve = false;    // env.resolve_symbol throws (an allocation failure inside the host)
    struct ResolveThrow {};

    // env.install_wrap / remove_wrap / chain_order: a stand-in for kiln.hooks' raw links (the real chain's order and
    // live behaviour are hooks_gate_test's). Order here: priority, then placement, NEWEST_FIRST ones first and newest.
    struct WrapLink {
        KilnHandle handle = 0;
        KilnOwner owner = 0;
        uintptr_t target = 0;
        void* fn = nullptr;
        int32_t priority = 0;
        bool newest_first = false;
        std::string label, before, after;
        bool live = true;
    };
    std::vector<WrapLink> wrap_links;  // under mu
    KilnHandle next_wrap_link = 5000;
    int wrap_removes = 0;
    KilnResult wrap_install_rc = KILN_OK;
    bool wrap_chain_known = true;
    std::function<void()> during_wrap_install;  // inside env.install_wrap, after the link is placed, outside mu
    std::function<void()> during_wrap_remove;   // inside env.remove_wrap, outside mu
    std::string call_refusal;                   // not empty: env.install_call and call_blocker refuse with it
    std::vector<std::string> call_log;          // env.log_call_refused, under mu

    size_t live_wrap_links() {
        std::lock_guard l(mu);
        return static_cast<size_t>(
            std::count_if(wrap_links.begin(), wrap_links.end(), [](const WrapLink& w) { return w.live; }));
    }

    int orig_frame_calls = 0;
    uint64_t orig_frame_ret = 0x5555ull;
    int call_with_frame_calls = 0;
    bool call_with_frame_fault = false;
    uint64_t call_with_frame_ret = 0x7777ull;
    uintptr_t last_call_target = 0;
    uint32_t last_call_nstack = 0;
    std::function<bool(uintptr_t, KilnCallFrame*, uint32_t)> call_with_frame_hook;

    std::atomic<int> notify_count{0};
    bool fault_next_sub = false;
    bool fault_next_tap = false;
    std::set<void*> fault_sub_users;
    std::set<void*> fault_tap_users;
    void* fault_after_sub_user = nullptr;
    struct FaultReport {
        std::string func_id, where, owner_name, label;
        KilnOwner owner = 0;
        KilnHandle handle = 0;
        uint32_t also_disabled = 0;
    };
    std::vector<FaultReport> fault_reports;  // under mu
    bool saw_in_orig_false = false;
    bool saw_in_orig_true = false;

    GameFunctionsEnv make_env(bool wire_hooks = true) {
        GameFunctionsEnv e{};
        e.side = side;
        e.image_base = image_base;
        e.image_size = image_size;
        e.resolve_symbol = [](void* c, std::string_view name, uintptr_t* out) -> bool {
            auto* h = static_cast<MockHost*>(c);
            std::lock_guard l(h->mu);
            if (h->throw_on_resolve) throw ResolveThrow{};
            auto it = h->symbols.find(std::string(name));
            if (it == h->symbols.end() || it->second == 0) return false;
            *out = it->second;
            return true;
        };
        e.feature_on = [](void* c, std::string_view cap) -> bool {
            auto* h = static_cast<MockHost*>(c);
            std::lock_guard l(h->mu);
            auto it = h->features.find(std::string(cap));
            return it == h->features.end() ? true : it->second;
        };
        e.on_thread = [](void* c, uint32_t kind) -> bool {
            auto* h = static_cast<MockHost*>(c);
            std::lock_guard l(h->mu);
            auto it = h->threads.find(kind);
            return it == h->threads.end() ? true : it->second;
        };
        e.owner_name = [](void* c, KilnOwner o) -> std::string {
            auto* h = static_cast<MockHost*>(c);
            std::lock_guard l(h->mu);
            auto it = h->owner_names.find(o);
            if (it != h->owner_names.end()) return it->second;
            return o == 0 ? "kiln" : ("owner:" + std::to_string(o));
        };
        e.owner_alive = [](void* c, KilnOwner o) -> bool {
            auto* h = static_cast<MockHost*>(c);
            std::lock_guard l(h->mu);
            return h->revoked_owners.count(o) == 0;
        };
        e.owner_is_advanced_mod = [](void* c, KilnOwner o) -> bool {
            auto* h = static_cast<MockHost*>(c);
            std::lock_guard l(h->mu);
            return h->advanced_mod_owners.count(o) != 0;
        };
        if (wire_hooks) {
            e.install_entry_hook = [](void* c, uint32_t func_idx, uintptr_t target, uint32_t, uint32_t, bool,
                                      KilnTypedFn trampoline, void* trampoline_user, KilnHandle* out) -> KilnResult {
                auto* h = static_cast<MockHost*>(c);
                std::lock_guard l(h->mu);
                if (h->fail_entry_install) return h->entry_install_rc != KILN_OK ? h->entry_install_rc : KILN_ERR_UNAVAILABLE;
                ++h->entry_hook_installs;
                KilnHandle hh = h->next_hook_handle++;
                h->installed_entry_trampolines[func_idx] = {trampoline, trampoline_user};
                h->link_continuations[hh] = target + 0x10000000ull;
                if (out) *out = hh;
                return KILN_OK;
            };
            e.install_tap_hook = [](void* c, uint32_t func_idx, uint32_t tap_idx, uintptr_t, bool checked,
                                    KilnMidFn trampoline, void* trampoline_user, KilnHandle* out) -> KilnResult {
                auto* h = static_cast<MockHost*>(c);
                std::lock_guard l(h->mu);
                if (h->fail_tap_install) return h->tap_install_rc != KILN_OK ? h->tap_install_rc : KILN_ERR_UNAVAILABLE;
                ++h->tap_hook_installs;
                h->tap_checked_flags.push_back(checked);
                KilnHandle hh = h->next_hook_handle++;
                h->installed_tap_trampolines[{func_idx, tap_idx}] = {trampoline, trampoline_user};
                if (out) *out = hh;
                return KILN_OK;
            };
        }
        e.install_wrap = [](void* c, KilnOwner owner, uintptr_t target, const KilnHookOrder* order, void* fn,
                            void** original, KilnHandle* out) -> KilnResult {
            auto* h = static_cast<MockHost*>(c);
            const auto text = [](KilnStr t) { return t.len ? std::string(t.ptr, t.len) : std::string(); };
            std::function<void()> during;
            {
                std::lock_guard l(h->mu);
                if (h->wrap_install_rc != KILN_OK) return h->wrap_install_rc;
                for (auto& w : h->wrap_links)
                    if (w.live && w.target == target && w.fn == fn) w.live = false;
                if (original) *original = reinterpret_cast<void*>(target + 0x20000000ull);
                *out = h->next_wrap_link++;
                h->wrap_links.push_back({*out, owner, target, fn, order->priority,
                                         (order->flags & KILN_HOOK_NEWEST_FIRST) != 0, text(order->label),
                                         text(order->before), text(order->after), true});
                during = h->during_wrap_install;
            }
            if (during) during();
            return KILN_OK;
        };
        e.remove_wrap = [](void* c, KilnHandle link) -> KilnResult {
            auto* h = static_cast<MockHost*>(c);
            std::function<void()> during;
            KilnResult rc = KILN_ERR_NOT_FOUND;
            {
                std::lock_guard l(h->mu);
                ++h->wrap_removes;
                for (auto& w : h->wrap_links)
                    if (w.live && w.handle == link) {
                        w.live = false;
                        rc = KILN_OK;
                    }
                during = h->during_wrap_remove;
            }
            if (during) during();
            return rc;
        };
        e.chain_order = [](void* c, uintptr_t target, std::vector<KilnHandle>* out) -> bool {
            auto* h = static_cast<MockHost*>(c);
            std::lock_guard l(h->mu);
            if (!h->wrap_chain_known) return false;
            std::vector<const WrapLink*> live;
            for (const auto& w : h->wrap_links)
                if (w.live && w.target == target) live.push_back(&w);
            std::stable_sort(live.begin(), live.end(), [](const WrapLink* a, const WrapLink* b) {
                if (a->priority != b->priority) return a->priority > b->priority;
                if (a->newest_first != b->newest_first) return a->newest_first;
                return a->newest_first && a->handle > b->handle;
            });
            for (const WrapLink* w : live) out->push_back(w->handle);
            return true;
        };
        // wrap_call: the same stand-in, keyed by the call's address
        e.install_call = [](void* c, KilnOwner owner, uintptr_t site, uintptr_t callee, const KilnHookOrder* order,
                            void* fn, void** original, KilnHandle* out, std::string* why) -> KilnResult {
            auto* h = static_cast<MockHost*>(c);
            std::function<void()> during;
            {
                std::lock_guard l(h->mu);
                if (!h->call_refusal.empty()) {
                    *why = h->call_refusal;
                    return KILN_ERR_UNAVAILABLE;
                }
                for (auto& w : h->wrap_links)
                    if (w.live && w.target == site && w.fn == fn) w.live = false;
                if (original) *original = reinterpret_cast<void*>(callee + 0x30000000ull);
                *out = h->next_wrap_link++;
                h->wrap_links.push_back({*out, owner, site, fn, order->priority,
                                         (order->flags & KILN_HOOK_NEWEST_FIRST) != 0,
                                         std::string(order->label.ptr, order->label.len), {}, {}, true});
                during = h->during_wrap_install;
            }
            if (during) during();
            return KILN_OK;
        };
        e.call_blocker = [](void* c, uintptr_t, uintptr_t) -> std::string {
            auto* h = static_cast<MockHost*>(c);
            std::lock_guard l(h->mu);
            return h->call_refusal;
        };
        e.call_order = e.chain_order;
        e.same_function = [](void*, uintptr_t a, uintptr_t b) { return a >> 12 == b >> 12; };  // 0x1000 bytes each
        e.log_call_refused = [](void* c, std::string_view call, std::string_view mod, std::string_view why) {
            auto* h = static_cast<MockHost*>(c);
            std::lock_guard l(h->mu);
            h->call_log.push_back(std::string(call) + "|" + std::string(mod) + "|" + std::string(why));
        };
        e.call_original_frame = [](void* c, KilnCallFrame* frame) -> KilnResult {
            auto* h = static_cast<MockHost*>(c);
            std::lock_guard l(h->mu);
            ++h->orig_frame_calls;
            frame->rax = h->orig_frame_ret;
            return KILN_OK;
        };
        e.caller_of = [](void* c, KilnHandle link) -> uintptr_t {
            auto* h = static_cast<MockHost*>(c);
            std::lock_guard l(h->mu);
            auto it = h->link_callers.find(link);
            return it == h->link_callers.end() ? 0 : it->second;
        };
        e.entry_continuation = [](void* c, KilnHandle link) -> uintptr_t {
            auto* h = static_cast<MockHost*>(c);
            std::lock_guard l(h->mu);
            auto it = h->link_continuations.find(link);
            return it == h->link_continuations.end() ? 0 : it->second;
        };
        e.continuation_has_links = [](void* c, KilnHandle) -> bool {
            auto* h = static_cast<MockHost*>(c);
            std::lock_guard l(h->mu);
            return h->continuation_links;
        };
        e.exchange_caller = [](void* c, KilnHandle link, uintptr_t caller) -> uintptr_t {
            auto* h = static_cast<MockHost*>(c);
            std::lock_guard l(h->mu);
            h->caller_exchanges.emplace_back(link, caller);
            const uintptr_t prev = h->link_callers[link];
            h->link_callers[link] = caller;
            return prev;
        };
        e.patch_len = [](void* c, uintptr_t addr) -> size_t {
            auto* h = static_cast<MockHost*>(c);
            std::lock_guard l(h->mu);
            auto it = h->patch_lens.find(addr);
            return it == h->patch_lens.end() ? 0 : it->second;
        };
        e.call_with_frame = [](void* c, uintptr_t target, KilnCallFrame* frame, uint32_t nstack) -> bool {
            auto* h = static_cast<MockHost*>(c);
            std::function<bool(uintptr_t, KilnCallFrame*, uint32_t)> hook;
            {
                std::lock_guard l(h->mu);
                ++h->call_with_frame_calls;
                h->last_call_target = target;
                h->last_call_nstack = nstack;
                hook = h->call_with_frame_hook;
                if (!hook) {
                    if (h->call_with_frame_fault) return false;
                    frame->rax = h->call_with_frame_ret;
                    return true;
                }
            }
            return hook(target, frame, nstack);
        };
        e.guarded_invoke_sub = [](void* c, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user,
                                  volatile const bool* in_orig) -> bool {
            auto* h = static_cast<MockHost*>(c);
            bool fault = false;
            bool fault_after = false;
            {
                std::lock_guard l(h->mu);
                if (in_orig) {
                    if (*in_orig) h->saw_in_orig_true = true;
                    else h->saw_in_orig_false = true;
                }
                if (h->fault_next_sub) {
                    h->fault_next_sub = false;
                    fault = true;
                } else if (h->fault_sub_users.count(user) != 0) {
                    fault = true;
                }
                fault_after = (h->fault_after_sub_user && h->fault_after_sub_user == user);
            }
            if (fault) return false;
            fn(call, user);
            if (fault_after) return false;
            return true;
        };
        e.guarded_invoke_tap = [](void* c, KilnGameTapFn fn, KilnRegisters* regs, uintptr_t caller, void* user) -> bool {
            auto* h = static_cast<MockHost*>(c);
            bool fault = false;
            {
                std::lock_guard l(h->mu);
                if (h->fault_next_tap) {
                    h->fault_next_tap = false;
                    fault = true;
                } else if (h->fault_tap_users.count(user) != 0) {
                    fault = true;
                }
            }
            if (fault) return false;
            fn(regs, caller, user);
            return true;
        };
        e.notify_changed = [](void* c) {
            static_cast<MockHost*>(c)->notify_count.fetch_add(1, std::memory_order_relaxed);
        };
        e.report_fault = [](void* c, const GameFunctionFault& f) {
            auto* h = static_cast<MockHost*>(c);
            std::lock_guard l(h->mu);
            h->fault_reports.push_back(FaultReport{std::string(f.func_id), std::string(f.where), std::string(f.owner_name),
                                                   std::string(f.label), f.owner, f.handle, f.also_disabled});
        };
        e.ctx = this;
        return e;
    }
};

// ---- Test 1: Single-hook multiplexing & phase / priority / LIFO ordering --------------------------------------------
void test_single_hook_multiplexing_and_order() {
    MockHost host;
    host.side = KILN_SIDE_CLIENT;
    host.symbols["ui/GameUiFrame"] = host.image_base + 0x10000;
    host.symbols["preview/UiSlotHook"] = host.image_base + 0x10047;
    host.symbols["ui/ConfirmFrameInsert"] = host.image_base + 0x1069b;
    host.owner_names[1] = "kiln.ui.values";
    host.owner_names[2] = "kiln.ui.map";
    host.owner_names[3] = "kiln.ui.hud";
    host.owner_names[4] = "kiln.ui.confirm";

    GameFunctionsCore core(host.make_env(true));
    const KilnGateFunctionsApi* api = core.table();
    check(api != nullptr, "mux: table() returns non-null KilnGateFunctionsApi");
    if (!api) return;
    check(api->count() == kFunctionCount, "mux: count() matches schema");

    KilnGameFuncInfo info{};
    info.size = sizeof(info);
    check(api->find(KilnStr{"ui.gameUiFrame", 14}, &info) == KILN_OK && info.stable_id == 0x00360001u &&
              info.state == KILN_GF_STATE_RESOLVED && info.rva == 0x10000,
          "mux: find(ui.gameUiFrame) resolved with RVA");

    std::vector<std::string> log;
    struct SubCtx {
        std::vector<std::string>* log;
        const char* tag;
        bool mutate_arg;
        bool mutate_ret;
    };

    auto before_cb = [](KilnGameFuncCall* c, void* u) {
        auto* ctx = static_cast<SubCtx*>(u);
        ctx->log->push_back(ctx->tag);
        if (ctx->mutate_arg) c->frame->gpr[0] += 1;
    };
    auto after_cb = [](KilnGameFuncCall* c, void* u) {
        auto* ctx = static_cast<SubCtx*>(u);
        ctx->log->push_back(ctx->tag);
        if (ctx->mutate_ret) c->frame->rax += 10;
    };
    auto obs_cb = [](KilnGameFuncCall* c, void* u) {
        auto* ctx = static_cast<SubCtx*>(u);
        ctx->log->push_back(ctx->tag);
        // Attempt to mutate frame in observe: must NOT leak out to caller or other observers.
        c->frame->rax = 0xDEADBEEFull;
        c->frame->gpr[0] = 0xBADull;
    };

    SubCtx b0{&log, "B0", true, false};
    SubCtx b90{&log, "B90", true, false};
    SubCtx b100{&log, "B100", true, false};
    SubCtx b110{&log, "B110", true, false};
    SubCtx a0{&log, "A0", false, true};
    SubCtx a90{&log, "A90", false, true};
    SubCtx a100{&log, "A100", false, true};
    SubCtx a110{&log, "A110", false, true};
    SubCtx o1{&log, "O1", false, false};
    SubCtx o2{&log, "O2", false, false};

    auto sub_fn = [&](KilnOwner owner, uint32_t phase, int32_t prio, KilnGameFuncFn fn, void* user, const char* lbl) {
        KilnGameFuncSubDesc d{};
        d.size = sizeof(d);
        d.func_id = 0x00360001u;
        d.phase = phase;
        d.priority = prio;
        d.label = KilnStr{lbl, std::strlen(lbl)};
        KilnHandle h = 0;
        const KilnResult rc = api->subscribe(owner, &d, fn, user, &h);
        check(rc == KILN_OK && h != 0, std::string("mux: subscribe ") + lbl);
        return h;
    };

    // Register out of priority order to verify sorting: before DESC (110->100->90->0), after ASC LIFO (0->90->100->110).
    KilnHandle hb90 = sub_fn(2, KILN_GF_PHASE_BEFORE, 90, before_cb, &b90, "b90");
    KilnHandle hb0 = sub_fn(4, KILN_GF_PHASE_BEFORE, 0, before_cb, &b0, "b0");
    KilnHandle hb110 = sub_fn(1, KILN_GF_PHASE_BEFORE, 110, before_cb, &b110, "b110");
    KilnHandle hb100 = sub_fn(3, KILN_GF_PHASE_BEFORE, 100, before_cb, &b100, "b100");
    KilnHandle ha100 = sub_fn(3, KILN_GF_PHASE_AFTER, 100, after_cb, &a100, "a100");
    KilnHandle ha0 = sub_fn(4, KILN_GF_PHASE_AFTER, 0, after_cb, &a0, "a0");
    KilnHandle ha110 = sub_fn(1, KILN_GF_PHASE_AFTER, 110, after_cb, &a110, "a110");
    KilnHandle ha90 = sub_fn(2, KILN_GF_PHASE_AFTER, 90, after_cb, &a90, "a90");
    KilnHandle ho2 = sub_fn(2, KILN_GF_PHASE_OBSERVE, 10, obs_cb, &o2, "o2");
    KilnHandle ho1 = sub_fn(1, KILN_GF_PHASE_OBSERVE, 50, obs_cb, &o1, "o1");
    (void)hb90; (void)hb0; (void)hb110; (void)hb100; (void)ha100; (void)ha0; (void)ha110; (void)ha90; (void)ho2; (void)ho1;

    check(host.entry_hook_installs == 1, "mux: 10 subscribers on ui.gameUiFrame installed EXACTLY 1 physical hook");

    KilnGameFuncInfo info2{};
    info2.size = sizeof(info2);
    check(api->info(0x00360001u, &info2) == KILN_OK && info2.state == KILN_GF_STATE_HOOKED && info2.subscriber_count == 10,
          "mux: info reports HOOKED and 10 subscribers");

    // Drive via physical trampoline (just like live kiln_hk_typed_dispatch!)
    auto [tramp, tramp_user] = host.installed_entry_trampolines[0];
    host.orig_frame_ret = 1000;
    KilnCallFrame frame{};
    frame.gpr[0] = 50;
    const uintptr_t verdict = tramp(&frame, tramp_user);
    check(verdict == KILN_TYPED_SKIP, "mux: entry trampoline returns KILN_TYPED_SKIP after dispatching original");
    check(host.orig_frame_calls == 1, "mux: original ran exactly once");
    check(frame.gpr[0] == 54, "mux: before subscribers mutated gpr[0] (50 -> 54) and observe did NOT corrupt it");
    check(frame.rax == 1040, "mux: after subscribers mutated rax (1000 -> 1040) and observe did NOT corrupt it");

    const std::vector<std::string> expected = {"B110", "B100", "B90", "B0", "A0", "A90", "A100", "A110", "O1", "O2"};
    check(log == expected, "mux: exact phase/priority/LIFO order (B110->B100->B90->B0 -> orig -> A0->A90->A100->A110 -> O1->O2)");

    // Same-priority tie-breaking: before seq ASC, after seq DESC.
    log.clear();
    SubCtx sb1{&log, "SB1", false, false}, sb2{&log, "SB2", false, false};
    SubCtx sa1{&log, "SA1", false, false}, sa2{&log, "SA2", false, false};
    sub_fn(1, KILN_GF_PHASE_BEFORE, 50, before_cb, &sb1, "sb1");
    sub_fn(2, KILN_GF_PHASE_BEFORE, 50, before_cb, &sb2, "sb2");
    sub_fn(1, KILN_GF_PHASE_AFTER, 50, after_cb, &sa1, "sa1");
    sub_fn(2, KILN_GF_PHASE_AFTER, 50, after_cb, &sa2, "sa2");
    check(host.entry_hook_installs == 1, "mux: adding more subs still only 1 physical hook");

    KilnCallFrame f2{};
    check(api->invoke_hook_for_test(0x00360001u, &f2, 0x9999) == KILN_OK, "mux: invoke_hook_for_test OK");
    const std::vector<std::string> expected2 = {
        "B110", "B100", "B90", "SB1", "SB2", "B0",
        "A0", "SA2", "SA1", "A90", "A100", "A110",
        "O1", "O2"};
    check(log == expected2, "mux: same-priority tie-break (before seq ASC, after seq DESC)");
}

// ---- Engine boundary: Kiln's own INT32_MIN subscriptions sit innermost, whatever the subscription order --------------
// Sweep s1 (job 1213-114032-1982151): a tied subscriber registered after the lifetime observer at INT32_MIN edited the
// retired record after the observer had read it. Advanced mods (5, 7, 8) and an owner made through KilnApi.owner_create
// (6, owner_may_alias false) rank above Kiln's (1, 2, 3) there.
void test_engine_boundary_order() {
    static const std::set<KilnOwner> external{6};
    const auto may_alias = [](void*, KilnOwner o) { return external.count(o) == 0; };
    struct Ctx {
        std::vector<std::string>* log;
        const char* tag;
        bool cancel;
    };
    const auto cb = [](KilnGameFuncCall* c, void* u) {
        auto* x = static_cast<Ctx*>(u);
        x->log->push_back(x->tag);
        if (x->cancel) c->flags |= KILN_GF_CALL_CANCELLED;
    };
    const auto fake_fn = [](KilnCallFrame* f, void* u) -> KilnResult {
        ++*static_cast<int*>(u);
        f->rax = 0x1111;
        return KILN_OK;
    };
    {
        MockHost host;
        host.side = KILN_SIDE_CLIENT;
        host.advanced_mod_owners = {5};
        GameFunctionsEnv env = host.make_env(false);
        env.owner_may_alias = may_alias;
        GameFunctionsCore core(env);
        const KilnGateFunctionsApi* api = core.table();
        if (!api) return;
        int fake_ran = 0;
        KilnHandle fh = 0;
        check(api->set_fake(0x00360005u, fake_fn, &fake_ran, &fh) == KILN_OK, "boundary: set_fake equipItem");
        std::vector<std::string> log;
        auto sub = [&](KilnOwner owner, uint32_t phase, int32_t priority, Ctx* ctx) {
            KilnGameFuncSubDesc d{};
            d.size = sizeof(d);
            d.func_id = 0x00360005u;
            d.phase = phase;
            d.priority = priority;
            KilnHandle h = 0;
            check(api->subscribe(owner, &d, cb, ctx, &h) == KILN_OK && h, std::string("boundary: subscribe ") + ctx->tag);
        };
        Ctx kb{&log, "KB", false}, ka{&log, "KA", false}, mb{&log, "MB", false}, ma{&log, "MA", false};
        Ctx xb{&log, "XB", false}, xa{&log, "XA", false}, sb{&log, "SB", false}, sa{&log, "SA", false};
        Ctx hb{&log, "HB", false}, ha{&log, "HA", false};
        // Kiln's boundary observer first, then tied subscribers: an advanced mod, an external owner, another service.
        sub(1, KILN_GF_PHASE_BEFORE, INT32_MIN, &kb);
        sub(1, KILN_GF_PHASE_AFTER, INT32_MIN, &ka);
        sub(5, KILN_GF_PHASE_BEFORE, INT32_MIN, &mb);
        sub(5, KILN_GF_PHASE_AFTER, INT32_MIN, &ma);
        sub(6, KILN_GF_PHASE_BEFORE, INT32_MIN, &xb);
        sub(6, KILN_GF_PHASE_AFTER, INT32_MIN, &xa);
        sub(2, KILN_GF_PHASE_BEFORE, INT32_MIN, &sb);
        sub(2, KILN_GF_PHASE_AFTER, INT32_MIN, &sa);
        sub(5, KILN_GF_PHASE_BEFORE, 10, &hb);
        sub(5, KILN_GF_PHASE_AFTER, 10, &ha);
        KilnCallFrame f{};
        check(api->invoke_hook_for_test(0x00360005u, &f, 0) == KILN_OK && fake_ran == 1 && f.rax == 0x1111,
              "boundary: the call ran the fake once");
        const std::vector<std::string> want = {"HB", "MB", "XB", "KB", "SB", "SA", "KA", "XA", "MA", "HA"};
        check(log == want, "boundary: Kiln's INT32_MIN BEFOREs run after every editor's, its AFTERs before every other's; "
                           "Kiln's own keep subscription order");
    }
    {
        // A cancel above the boundary never reaches it: an owner-only AFTER of Kiln's at INT32_MIN does not run even
        // though it subscribed before the cancelling BEFORE; a mod's tied AFTER that subscribed earlier still does.
        MockHost host;
        host.side = KILN_SIDE_CLIENT;
        host.advanced_mod_owners = {7, 8};
        GameFunctionsEnv env = host.make_env(false);
        env.owner_may_alias = may_alias;
        GameFunctionsCore core(env);
        const KilnGateFunctionsApi* api = core.table();
        if (!api) return;
        int fake_ran = 0;
        KilnHandle fh = 0;
        check(api->set_fake(0x00360005u, fake_fn, &fake_ran, &fh) == KILN_OK, "boundary cancel: set_fake equipItem");
        std::vector<std::string> log;
        auto sub = [&](KilnOwner owner, uint32_t phase, Ctx* ctx) {
            KilnGameFuncSubDesc d{};
            d.size = sizeof(d);
            d.func_id = 0x00360005u;
            d.phase = phase;
            d.priority = INT32_MIN;
            KilnHandle h = 0;
            check(api->subscribe(owner, &d, cb, ctx, &h) == KILN_OK && h,
                  std::string("boundary cancel: subscribe ") + ctx->tag);
        };
        Ctx k3a{&log, "K3A", false}, m8a{&log, "M8A", false}, xb{&log, "XB", true}, k1b{&log, "K1B", false};
        Ctx m7a{&log, "M7A", false};
        sub(3, KILN_GF_PHASE_AFTER, &k3a);
        sub(8, KILN_GF_PHASE_AFTER, &m8a);
        sub(6, KILN_GF_PHASE_BEFORE, &xb);
        sub(1, KILN_GF_PHASE_BEFORE, &k1b);
        sub(7, KILN_GF_PHASE_AFTER, &m7a);
        KilnCallFrame f{};
        check(api->invoke_hook_for_test(0x00360005u, &f, 0) == KILN_OK && fake_ran == 0,
              "boundary cancel: the cancelled call skipped the fake");
        const std::vector<std::string> want = {"XB", "M8A"};
        check(log == want, "boundary cancel: only the AFTERs above the cancelling BEFORE in chain order ran");
    }
}

// ---- Test 2: Cancel in before (allowed vs denied) -------------------------------------------------------------------
void test_cancel_semantics() {
    MockHost host;
    host.side = KILN_SIDE_CLIENT;
    GameFunctionsCore core(host.make_env(false));
    const KilnGateFunctionsApi* api = core.table();
    if (!api) return;

    // 2a) Allowed on items.equipItem (0x00360005, KILN_GF_MODE_CANCEL set)
    int second_before_ran = 0, fake_ran = 0, after_saw_cancel = 0, obs_saw_cancel = 0;
    uint64_t obs_ret = 0;

    KilnHandle fh = 0;
    auto fake_fn = [](KilnCallFrame* f, void* u) -> KilnResult {
        ++(*static_cast<int*>(u));
        f->rax = 0x1111;
        return KILN_OK;
    };
    check(api->set_fake(0x00360005u, fake_fn, &fake_ran, &fh) == KILN_OK, "cancel: set_fake equipItem");

    KilnGameFuncSubDesc d{};
    d.size = sizeof(d);
    d.func_id = 0x00360005u;
    d.phase = KILN_GF_PHASE_BEFORE;
    d.priority = 100;
    KilnHandle h1 = 0, h2 = 0, h3 = 0, h4 = 0;
    check(api->subscribe(1, &d, [](KilnGameFuncCall* c, void*) {
        c->frame->rax = 0xCAFE;
        c->flags |= KILN_GF_CALL_CANCELLED;
    }, nullptr, &h1) == KILN_OK, "cancel: sub before high");

    d.priority = 50;
    check(api->subscribe(2, &d, [](KilnGameFuncCall*, void* u) {
        ++(*static_cast<int*>(u));
    }, &second_before_ran, &h2) == KILN_OK, "cancel: sub before low");

    d.phase = KILN_GF_PHASE_AFTER;
    d.priority = 200;  // above the cancelling BEFORE: reached
    check(api->subscribe(3, &d, [](KilnGameFuncCall* c, void* u) {
        if (c->flags & KILN_GF_CALL_CANCELLED) ++(*static_cast<int*>(u));
    }, &after_saw_cancel, &h3) == KILN_OK, "cancel: sub after");
    d.priority = 0;  // below it, and owner 5 has no BEFORE: not reached
    int low_after_ran = 0;
    KilnHandle h3b = 0;
    check(api->subscribe(5, &d, [](KilnGameFuncCall*, void* u) { ++(*static_cast<int*>(u)); }, &low_after_ran,
                         &h3b) == KILN_OK, "cancel: sub low after");

    d.phase = KILN_GF_PHASE_OBSERVE;
    struct ObsState { int* saw; uint64_t* ret; } obs_st{&obs_saw_cancel, &obs_ret};
    check(api->subscribe(4, &d, [](KilnGameFuncCall* c, void* u) {
        auto* s = static_cast<ObsState*>(u);
        if (c->flags & KILN_GF_CALL_CANCELLED) ++(*s->saw);
        *s->ret = c->frame->rax;
    }, &obs_st, &h4) == KILN_OK, "cancel: sub observe");

    KilnCallFrame frame{};
    check(api->invoke_hook_for_test(0x00360005u, &frame, 0x1234) == KILN_OK, "cancel: invoke equipItem");
    check(second_before_ran == 0, "cancel: lower-priority before skipped on cancel");
    check(fake_ran == 0, "cancel: original/fake skipped on cancel");
    check(frame.rax == 0xCAFE, "cancel: return value set before cancel preserved");
    check(after_saw_cancel == 1 && obs_saw_cancel == 1 && obs_ret == 0xCAFE, "cancel: after and observe saw KILN_GF_CALL_CANCELLED and rax");
    check(low_after_ran == 0, "cancel: an AFTER below the cancel that the call never reached does not run");

    // 2b) Denied on ui.gameUiFrame (0x00360001, KILN_GF_MODE_CANCEL NOT set)
    int ui_second_before = 0, ui_fake_ran = 0, ui_after_cancelled = 0;
    KilnHandle ufh = 0, uh1 = 0, uh2 = 0, uh3 = 0;
    check(api->set_fake(0x00360001u, fake_fn, &ui_fake_ran, &ufh) == KILN_OK, "cancel-denied: set_fake");
    d.func_id = 0x00360001u;
    d.phase = KILN_GF_PHASE_BEFORE;
    d.priority = 100;
    check(api->subscribe(1, &d, [](KilnGameFuncCall* c, void*) {
        c->flags |= KILN_GF_CALL_CANCELLED;  // unauthorized!
    }, nullptr, &uh1) == KILN_OK, "cancel-denied: sub before 1");
    d.priority = 50;
    check(api->subscribe(2, &d, [](KilnGameFuncCall*, void* u) {
        ++(*static_cast<int*>(u));
    }, &ui_second_before, &uh2) == KILN_OK, "cancel-denied: sub before 2");
    d.phase = KILN_GF_PHASE_AFTER;
    check(api->subscribe(3, &d, [](KilnGameFuncCall* c, void* u) {
        if (c->flags & KILN_GF_CALL_CANCELLED) ++(*static_cast<int*>(u));
    }, &ui_after_cancelled, &uh3) == KILN_OK, "cancel-denied: sub after");

    KilnCallFrame uf{};
    check(api->invoke_hook_for_test(0x00360001u, &uf, 0) == KILN_OK, "cancel-denied: invoke");
    check(ui_second_before == 1 && ui_fake_ran == 1 && ui_after_cancelled == 0,
          "cancel-denied: CANCELLED flag stripped, second before and original still ran");
}

// ---- Test 3: Override later-wins, conflicts, call_original, fault fallback, conflict clearing -----------------------
void test_override_and_conflicts() {
    static const FuncDesc kCustomFuncs[] = {
        {"test.overridable", "Overridable Fn", "test/Overridable", "test.cap", 0x00990001u,
         KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY, KILN_GF_STABILITY_ADVANCED,
         KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER |
             KILN_GF_MODE_CANCEL | KILN_GF_MODE_OVERRIDE,
         2u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
    };

    MockHost host;
    host.symbols["test/Overridable"] = host.image_base + 0x20000;
    host.owner_names[10] = "mod:alpha";
    host.owner_names[20] = "mod:beta";
    host.owner_names[30] = "mod:gamma";

    GameFunctionsCore core(host.make_env(true), kCustomFuncs, 1);
    const KilnGateFunctionsApi* api = core.table();
    if (!api) return;

    int fake_calls = 0;
    KilnHandle fh = 0;
    check(api->set_fake(0x00990001u, [](KilnCallFrame* f, void* u) -> KilnResult {
        ++(*static_cast<int*>(u));
        f->rax = f->gpr[0] + 100;
        return KILN_OK;
    }, &fake_calls, &fh) == KILN_OK, "override: set_fake");

    struct OvCtx {
        const KilnGateFunctionsApi* api;
        int runs = 0;
        bool call_orig = false;
        bool call_orig_twice = false;
        uint64_t add_ret = 0;
        bool saw_overridden_flag = false;
        bool saw_orig_called_flag = false;
    };
    OvCtx ovA{api, 0, true, true, 1, false, false};
    OvCtx ovB{api, 0, true, true, 2, false, false};
    OvCtx ovC{api, 0, false, false, 999, false, false};

    auto ov_cb = [](KilnGameFuncCall* c, void* u) {
        auto* o = static_cast<OvCtx*>(u);
        ++o->runs;
        o->saw_overridden_flag = (c->flags & KILN_GF_CALL_OVERRIDDEN) != 0;
        if (o->call_orig) {
            check(o->api->call_original(c) == KILN_OK, "override: first call_original OK");
            o->saw_orig_called_flag = (c->flags & KILN_GF_CALL_ORIG_CALLED) != 0;
            if (o->call_orig_twice) {
                check(o->api->call_original(c) == KILN_OK, "override: second call_original safe no-op");
            }
            c->frame->rax += o->add_ret;
        } else {
            c->frame->rax = o->add_ret;
        }
    };

    auto sub_ov = [&](KilnOwner owner, OvCtx* ctx, const char* lbl) {
        KilnGameFuncSubDesc d{};
        d.size = sizeof(d);
        d.func_id = 0x00990001u;
        d.phase = KILN_GF_PHASE_OVERRIDE;
        d.label = KilnStr{lbl, std::strlen(lbl)};
        KilnHandle h = 0;
        check(api->subscribe(owner, &d, ov_cb, ctx, &h) == KILN_OK, std::string("override: subscribe ") + lbl);
        return h;
    };

    KilnHandle hA = sub_ov(10, &ovA, "alpha-override");
    KilnHandle hB = sub_ov(20, &ovB, "beta-override");

    // Check conflict metadata + report_json
    KilnGameFuncInfo fi{};
    fi.size = sizeof(fi);
    check(api->info(0x00990001u, &fi) == KILN_OK && fi.override_count == 2 && fi.conflict_count == 1,
          "override: info reports 2 overrides, 1 conflict");

    size_t rlen = 0;
    check(api->report_json(nullptr, 0, &rlen) == KILN_ERR_BUFFER_TOO_SMALL && rlen > 20, "override: report_json length query");
    std::string rbuf(rlen + 1, '\0');
    check(api->report_json(rbuf.data(), rbuf.size(), &rlen) == KILN_OK, "override: report_json copy");
    const json rep = json::parse(rbuf.substr(0, rlen), nullptr, false);
    check(rep.is_object() && rep.value("format", 0) == 1, "override: report_json valid format 1");
    check(rep["counts"].value("overrides", 0) == 2 && rep["counts"].value("conflicts", 0) == 1 &&
              rep["counts"].value("hooked", 0) == 1 && rep["counts"].value("subscribers", 0) == 2,
          "override: report_json counts accurate");
    check(rep["conflicts"].is_array() && rep["conflicts"].size() == 1 &&
              rep["conflicts"][0].value("function", "") == "test.overridable" &&
              rep["conflicts"][0].value("displayName", "") == "Overridable Fn" &&
              rep["conflicts"][0].value("symbol", "") == "test/Overridable" &&
              rep["conflicts"][0].value("kind", "") == "override" &&
              rep["conflicts"][0].value("winner", "") == "mod:beta" &&
              rep["conflicts"][0].value("winnerLabel", "") == "beta-override" &&
              rep["conflicts"][0]["losers"].size() == 1 &&
              rep["conflicts"][0]["losers"][0].value("owner", "") == "mod:alpha" &&
              rep["conflicts"][0]["losers"][0].value("label", "") == "alpha-override",
          "override: report_json conflict winner/losers exact");

    // Dispatch: later-wins (beta) runs, alpha does not; call_original runs fake once even when called twice!
    KilnCallFrame frame{};
    frame.gpr[0] = 5;
    check(api->invoke_hook_for_test(0x00990001u, &frame, 0) == KILN_OK, "override: invoke");
    check(ovA.runs == 0 && ovB.runs == 1, "override: later-wins beta ran, alpha did not");
    check(ovB.saw_overridden_flag && ovB.saw_orig_called_flag, "override: flags OVERRIDDEN and ORIG_CALLED set");
    check(fake_calls == 1 && frame.rax == 107, "override: call_original ran fake once (5 + 100 + 2 = 107)");

    // Invalid call_original outside active override context
    KilnGameFuncCall bogus{};
    bogus.size = sizeof(bogus);
    bogus.reserved = reinterpret_cast<void*>(0x12345);
    check(api->call_original(&bogus) == KILN_ERR_INVALID_ARGUMENT, "override: bogus call_original rejected safely");
    check(api->call_original(nullptr) == KILN_ERR_INVALID_ARGUMENT, "override: null call_original rejected");

    // Winning override faults BEFORE calling original -> disabled + fallback runs original!
    KilnHandle hC = sub_ov(30, &ovC, "gamma-fault-override");
    {
        std::lock_guard l(host.mu);
        host.fault_sub_users.insert(&ovC);
    }
    KilnCallFrame f_fault{};
    f_fault.gpr[0] = 10;
    check(api->invoke_hook_for_test(0x00990001u, &f_fault, 0) == KILN_OK, "override: invoke with faulting winner");
    check(ovC.runs == 0 && fake_calls == 2 && f_fault.rax == 110,
          "override: faulting winner disabled and fell back to original (10 + 100 = 110)");
    check(api->info(0x00990001u, &fi) == KILN_OK && fi.override_count == 2 && fi.conflict_count == 1,
          "override: faulted gamma removed automatically (back to 2 overrides)");
    (void)hC;

    // Unsubscribe beta -> conflict clears, alpha now wins!
    check(api->unsubscribe(hB) == KILN_OK, "override: unsubscribe beta");
    check(api->info(0x00990001u, &fi) == KILN_OK && fi.override_count == 1 && fi.conflict_count == 0,
          "override: conflict cleared on unsubscribe");
    const json rep2 = json::parse(core.report_json_string());
    check(rep2["counts"].value("conflicts", -1) == 0 && rep2["conflicts"].empty() &&
              rep2["counts"].value("faults", 0) == 1,
          "override: report_json conflicts empty and fault counted");

    KilnCallFrame f_alpha{};
    f_alpha.gpr[0] = 20;
    check(api->invoke_hook_for_test(0x00990001u, &f_alpha, 0) == KILN_OK, "override: invoke after beta unsubscribed");
    check(ovA.runs == 1 && fake_calls == 3 && f_alpha.rax == 121, "override: alpha now runs (20 + 100 + 1 = 121)");
    check(core.revoke_owner(10) == 1, "override: revoke_owner removes alpha");
    check(api->unsubscribe(hA) == KILN_ERR_NOT_FOUND, "override: double unsubscribe returns NOT_FOUND");
}

// ---- Test 4: Taps (observe read-only, modify write_mask, overlapping tap refusal, fault discard) --------------------
void test_taps_and_write_mask() {
    static const TapDesc kCustomTaps[] = {
        {"obsOnly", "tap/ObsOnly", "tap.cap", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RAX, 0ull},
        {"modTap", "tap/ModTap", "tap.cap", KILN_GF_TAP_MODIFY, true,
         KILN_GF_REG_RAX | KILN_GF_REG_RBX | KILN_GF_REG_XMM0,
         KILN_GF_REG_RAX | KILN_GF_REG_XMM0 | KILN_GF_REG_R12 | KILN_GF_REG_RFLAGS},
        {"overlapTap", "tap/OverlapTap", "tap.cap", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RCX, 0ull},
        {"sameAddrTap", "tap/SameAddrTap", "tap.cap", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RCX, 0ull},
        {"fiveByteTap", "tap/FiveByteTap", "tap.cap", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RCX, 0ull},
        {"twelveByteTap", "tap/TwelveByteTap", "tap.cap", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RCX, 0ull},
    };
    static const TapDesc kOtherFnTaps[] = {
        {"crossOverlap", "tap/CrossOverlap", "tap.cap", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RCX, 0ull},
    };
    static const FuncDesc kCustomFuncs[] = {
        {"test.tapped", "Tapped Fn", "tap/Fn", "tap.cap", 0x00990002u,
         KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY, KILN_GF_STABILITY_SERVICE,
         0u, 1u, 0u, KILN_SIG_VOID, 0u, false, kCustomTaps, 6u},
        {"test.tappedOther", "Other Tapped Fn", "tap/FnOther", "tap.cap", 0x00990003u,
         KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY, KILN_GF_STABILITY_SERVICE,
         0u, 1u, 0u, KILN_SIG_VOID, 0u, false, kOtherFnTaps, 1u},
    };

    // Exhaustive apply_reg_write_mask check across all 35 bits
    {
        KilnRegisters dst{}, src{};
        std::memset(&dst, 0x11, sizeof(dst));
        std::memset(&src, 0x22, sizeof(src));
        apply_reg_write_mask(&dst, src, 0ull);
        KilnRegisters ref11{};
        std::memset(&ref11, 0x11, sizeof(ref11));
        check(std::memcmp(&dst, &ref11, sizeof(dst)) == 0, "write_mask: 0 mask changes nothing");

        const uint64_t all35 = (1ull << 35) - 1ull;
        apply_reg_write_mask(&dst, src, all35);
        check(std::memcmp(&dst, &src, sizeof(dst)) == 0, "write_mask: all 35 bits copy entire KilnRegisters");

        // Single bit spot check: RIP only
        std::memset(&dst, 0x11, sizeof(dst));
        apply_reg_write_mask(&dst, src, KILN_GF_REG_RIP);
        check(dst.rip == src.rip && dst.trampoline_rsp == ref11.trampoline_rsp && dst.rax == ref11.rax &&
                  dst.xmm15.bytes[0] == 0x11,
              "write_mask: KILN_GF_REG_RIP copies only rip");
    }

    MockHost host;
    host.symbols["tap/Fn"] = host.image_base + 0x30000;
    host.symbols["tap/FnOther"] = host.image_base + 0x31000;
    host.symbols["tap/ObsOnly"] = host.image_base + 0x30100;
    host.symbols["tap/ModTap"] = host.image_base + 0x30200;
    host.symbols["tap/OverlapTap"] = host.image_base + 0x30204;     // 4 bytes from ModTap (< 5 -> MUST REFUSE!)
    host.symbols["tap/SameAddrTap"] = host.image_base + 0x30200;    // 0 bytes from ModTap (exact alias -> ALLOWED)
    host.symbols["tap/FiveByteTap"] = host.image_base + 0x30205;    // 5 bytes from ModTap (>= 5 -> ALLOWED)
    host.symbols["tap/TwelveByteTap"] = host.image_base + 0x3020C;  // 12 bytes from ModTap (GlideGravity/FlightGravity -> ALLOWED)
    host.symbols["tap/CrossOverlap"] = host.image_base + 0x30202;   // 2 bytes from ModTap on another function (< 5 -> MUST REFUSE!)

    GameFunctionsCore core(host.make_env(true), kCustomFuncs, 2);
    const KilnGateFunctionsApi* api = core.table();
    if (!api) return;

    // Modify denied on observe-only tap
    KilnGameFuncTapDesc td{};
    td.size = sizeof(td);
    td.func_id = 0x00990002u;
    td.tap_index = 0;  // obsOnly
    td.mode = KILN_GF_TAP_MODIFY;
    KilnHandle th = 0;
    check(api->subscribe_tap(1, &td, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &th) == KILN_GF_ERR_MODE_DENIED,
          "tap: MODIFY denied on observe-only tap");

    // Observe allowed on modify tap! Must NOT mutate live regs
    td.tap_index = 1;  // modTap
    td.mode = KILN_GF_TAP_OBSERVE;
    td.priority = 100;
    int obs_ran = 0;
    KilnHandle h_obs = 0;
    check(api->subscribe_tap(1, &td, [](KilnRegisters* r, uintptr_t, void* u) {
        ++(*static_cast<int*>(u));
        r->rax = 0x999999;
        r->rbx = 0x888888;
    }, &obs_ran, &h_obs) == KILN_OK, "tap: OBSERVE allowed on modify tap");
    check(host.tap_hook_installs == 1 && !host.tap_checked_flags.empty() && host.tap_checked_flags[0] == true,
          "tap: installed 1 checked mid hook");

    // Modify subscriber on same modTap -> reuses the 1 physical hook!
    td.mode = KILN_GF_TAP_MODIFY;
    td.priority = 50;
    KilnHandle h_mod = 0;
    check(api->subscribe_tap(2, &td, [](KilnRegisters* r, uintptr_t, void*) {
        r->rax = 0xAAA1;          // IN write_mask
        r->rbx = 0xBBB2;          // NOT in write_mask
        r->rcx = 0xCCC3;          // NOT in write_mask
        r->r12 = 0x1212;          // IN write_mask
        r->rflags = 0x246;        // IN write_mask
        r->rip = 0xBADBAD;        // NOT in write_mask
        std::memset(r->xmm0.bytes, 0x7A, 16);  // IN write_mask
        std::memset(r->xmm1.bytes, 0x7B, 16);  // NOT in write_mask
    }, nullptr, &h_mod) == KILN_OK, "tap: MODIFY subscribed on modTap");
    check(host.tap_hook_installs == 1, "tap: second subscriber on same tap does NOT install a second mid hook");

    KilnRegisters regs{};
    regs.rax = 1; regs.rbx = 2; regs.rcx = 3; regs.r12 = 12; regs.rflags = 0x200; regs.rip = 0x4000;
    std::memset(regs.xmm0.bytes, 0x01, 16);
    std::memset(regs.xmm1.bytes, 0x02, 16);

    check(api->trigger_tap_for_test(0x00990002u, 1, &regs, 0xABCD) == KILN_OK, "tap: trigger_tap_for_test");
    check(obs_ran == 1, "tap: observe ran");
    check(regs.rax == 0xAAA1 && regs.r12 == 0x1212 && regs.rflags == 0x246 && regs.xmm0.bytes[0] == 0x7A,
          "tap: write_mask registers committed");
    check(regs.rbx == 2 && regs.rcx == 3 && regs.rip == 0x4000 && regs.xmm1.bytes[0] == 0x02,
          "tap: non-write_mask registers strictly preserved");

    // Overlapping tap (4 bytes from modTap, < 5) MUST be refused!
    td.tap_index = 2;  // overlapTap (+4 bytes)
    td.mode = KILN_GF_TAP_OBSERVE;
    KilnHandle h_ov = 0;
    check(api->subscribe_tap(3, &td, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &h_ov) == KILN_ERR_UNAVAILABLE,
          "tap: overlapping tap (< 5 bytes apart) refused with KILN_ERR_UNAVAILABLE");
    check(host.tap_hook_installs == 1, "tap: refused overlap did not install hook");

    // Cross-function overlapping tap (2 bytes from modTap, < 5) MUST be refused!
    KilnGameFuncTapDesc td_cross{};
    td_cross.size = sizeof(td_cross);
    td_cross.func_id = 0x00990003u;
    td_cross.tap_index = 0;
    td_cross.mode = KILN_GF_TAP_OBSERVE;
    KilnHandle h_cross = 0;
    check(api->subscribe_tap(3, &td_cross, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &h_cross) == KILN_ERR_UNAVAILABLE,
          "tap: cross-function overlapping tap (< 5 bytes apart) refused with KILN_ERR_UNAVAILABLE");
    check(host.tap_hook_installs == 1, "tap: refused cross-function overlap did not install hook");

    // Exact same address (0 bytes apart), 5 bytes apart, and 12 bytes apart (GlideGravity/FlightGravity) ALL allowed!
    td.tap_index = 3;  // sameAddrTap (0 bytes)
    KilnHandle h_same = 0;
    check(api->subscribe_tap(3, &td, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &h_same) == KILN_OK,
          "tap: exact-same-address tap (0 bytes apart) allowed");
    td.tap_index = 4;  // fiveByteTap (+5 bytes)
    KilnHandle h_five = 0;
    check(api->subscribe_tap(3, &td, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &h_five) == KILN_OK,
          "tap: 5-byte-separated tap allowed");
    td.tap_index = 5;  // twelveByteTap (+12 bytes)
    KilnHandle h_twelve = 0;
    check(api->subscribe_tap(3, &td, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &h_twelve) == KILN_OK,
          "tap: 12-byte-separated tap allowed");

    // Faulting modify tap discards edits and disables only that subscriber
    int mod_fault_marker = 0;
    td.tap_index = 1;
    td.mode = KILN_GF_TAP_MODIFY;
    td.priority = 200;
    KilnHandle h_fault_mod = 0;
    check(api->subscribe_tap(4, &td, [](KilnRegisters* r, uintptr_t, void*) {
        r->rax = 0xDEAD;
    }, &mod_fault_marker, &h_fault_mod) == KILN_OK, "tap: sub faulting modifier");
    {
        std::lock_guard l(host.mu);
        host.fault_tap_users.insert(&mod_fault_marker);
    }
    check(api->unsubscribe(h_mod) == KILN_OK, "tap: unsubscribe clean modifier");
    regs.rax = 0x55;
    check(api->trigger_tap_for_test(0x00990002u, 1, &regs, 0) == KILN_OK, "tap: trigger with faulting modifier");
    check(regs.rax == 0x55, "tap: faulting modifier did NOT corrupt rax");
    KilnGameFuncTapInfo ti{};
    ti.size = sizeof(ti);
    check(api->tap_info(0x00990002u, 1, &ti) == KILN_OK && ti.subscriber_count == 1,
          "tap: faulting modifier disabled, clean observer remains (count == 1)");
}

// ---- Test 5: call() validation, stability, SEH fault, ScopedFake ----------------------------------------------------
void test_call_and_validation() {
    MockHost host;
    host.side = KILN_SIDE_SERVER;
    host.symbols["items/EquipItem"] = host.image_base + 0x50000;
    host.symbols["items/GetItemVolume"] = host.image_base + 0x51000;
    host.symbols["clientitems/UiDispatch"] = host.image_base + 0x60000;
    host.advanced_mod_owners.insert(50);
    host.revoked_owners.insert(99);

    GameFunctionsCore core(host.make_env(false));
    const KilnGateFunctionsApi* api = core.table();
    if (!api) return;

    KilnCallFrame frame{};
    KilnGameFuncInfo fi_shared{};
    fi_shared.size = sizeof(fi_shared);
    // Wrong side (ui.dispatchCommand is CLIENT-only, host is SERVER)
    check(api->call(1, 0x00360003u, &frame) == KILN_GF_ERR_WRONG_SIDE, "call: wrong side -> KILN_GF_ERR_WRONG_SIDE");
    // Mode denied (combat.applyDamage has modes == 0, no CALL)
    check(api->call(1, 0x00360006u, &frame) == KILN_GF_ERR_MODE_DENIED, "call: mode denied -> KILN_GF_ERR_MODE_DENIED");
    // Revoked owner
    check(api->call(99, 0x00360005u, &frame) == KILN_ERR_REVOKED, "call: revoked owner -> KILN_ERR_REVOKED");
    // Null frame
    check(api->call(1, 0x00360005u, nullptr) == KILN_ERR_INVALID_ARGUMENT, "call: null frame -> INVALID_ARGUMENT");
    // Unknown id
    check(api->call(1, 0xDEADBEEFu, &frame) == KILN_ERR_NOT_FOUND, "call: unknown id -> NOT_FOUND");
    // Wrong thread
    host.threads[KILN_GF_THREAD_JOB_WORKER] = false;
    check(api->call(1, 0x00360005u, &frame) == KILN_ERR_WRONG_THREAD, "call: wrong thread -> KILN_ERR_WRONG_THREAD");
    host.threads[KILN_GF_THREAD_JOB_WORKER] = true;
    // Capability off on 1:1 gated function (items.getItemVolume -> items.volume) returns UNAVAILABLE,
    // while shared multi-feature items.equipItem stays ungated even when items.equip is off!
    host.features["items.volume"] = false;
    check(api->call(1, kiln::gate::functions::items::getItemVolume::kStableId, &frame) == KILN_ERR_UNAVAILABLE,
          "call: capability off -> KILN_ERR_UNAVAILABLE");
    host.features["items.volume"] = true;
    host.features["items.equip"] = false;
    check(api->info(0x00360005u, &fi_shared) == KILN_OK && fi_shared.state == KILN_GF_STATE_RESOLVED,
          "call: shared items.equipItem stays resolved when items.equip is off");
    host.features["items.equip"] = true;

    // Advanced mod allowed on items.equipItem (ADVANCED), denied on SERVICE/INTERNAL
    check(api->call(50, 0x00360005u, &frame) == KILN_OK && frame.rax == host.call_with_frame_ret,
          "call: advanced mod allowed on ADVANCED function");
    check(host.call_with_frame_calls == 1 && host.last_call_target == host.image_base + 0x50000,
          "call: invoked call_with_frame with resolved target");

    // SEH fault in call_with_frame -> KILN_GF_ERR_FAULTED + fault count incremented
    host.call_with_frame_fault = true;
    check(api->call(1, 0x00360005u, &frame) == KILN_GF_ERR_FAULTED, "call: SEH fault -> KILN_GF_ERR_FAULTED");
    host.call_with_frame_fault = false;
    const json rep = json::parse(core.report_json_string());
    check(rep["counts"].value("calls", 0) == 2 && rep["counts"].value("faults", 0) == 1,
          "call: report_json counts calls=2 and faults=1");

    // Stability is informational: mods may subscribe to and call SERVICE functions (modes/side/thread/cap still apply)
    MockHost chost;
    chost.side = KILN_SIDE_CLIENT;
    chost.symbols["ui/GameUiFrame"] = chost.image_base + 0x10000;
    chost.symbols["clientitems/UiDispatch"] = chost.image_base + 0x20000;
    chost.advanced_mod_owners.insert(50);
    chost.owner_names[50] = "native:sample-mod";
    GameFunctionsCore ccore(chost.make_env(false));
    const KilnGateFunctionsApi* capi = ccore.table();
    KilnGameFuncSubDesc d{};
    d.size = sizeof(d);
    d.func_id = 0x00360001u;  // ui.gameUiFrame (SERVICE)
    d.phase = KILN_GF_PHASE_OBSERVE;
    d.flags = KILN_GF_SUB_ADVANCED_MOD;
    KilnHandle h = 0, h2 = 0, h3 = 0;
    check(capi->subscribe(1, &d, [](KilnGameFuncCall*, void*) {}, nullptr, &h) == KILN_OK,
          "stability: KILN_GF_SUB_ADVANCED_MOD allowed on SERVICE function");
    d.flags = 0;
    check(capi->subscribe(50, &d, [](KilnGameFuncCall*, void*) {}, nullptr, &h2) == KILN_OK,
          "stability: owner_is_advanced_mod allowed on SERVICE function");
    check(capi->call(50, 0x00360003u, &frame) == KILN_OK,
          "stability: owner_is_advanced_mod allowed call() on SERVICE function");
    // Allowed on items.equipItem (ADVANCED)
    d.func_id = 0x00360005u;
    d.flags = KILN_GF_SUB_ADVANCED_MOD;
    check(capi->subscribe(50, &d, [](KilnGameFuncCall*, void*) {}, nullptr, &h3) == KILN_OK,
          "stability: advanced mod allowed on ADVANCED function");
    for (KilnHandle hh : {h, h2, h3}) capi->unsubscribe(hh);
}

// ---- Test 6: destroy_user contract + TSan multi-threaded stress -----------------------------------------------------
void test_destroy_user_and_tsan() {
    MockHost host;
    host.side = KILN_SIDE_CLIENT;
    host.symbols["ui/GameUiFrame"] = host.image_base + 0x10000;
    host.symbols["preview/UiSlotHook"] = host.image_base + 0x10047;
    host.revoked_owners.insert(777);

    GameFunctionsCore core(host.make_env(true));
    const KilnGateFunctionsApi* api = core.table();
    if (!api) return;

    std::atomic<int> destroyed{0};
    auto dtor = [](void* u) {
        static_cast<std::atomic<int>*>(u)->fetch_add(1, std::memory_order_acq_rel);
    };

    // Failed subscribes MUST NOT call destroy_user!
    KilnGameFuncSubDesc d{};
    d.size = sizeof(d);
    d.func_id = 0x00360001u;
    d.phase = KILN_GF_PHASE_OVERRIDE;  // denied mode
    d.destroy_user = dtor;
    KilnHandle h = 0;
    check(api->subscribe(1, &d, [](KilnGameFuncCall*, void*) {}, &destroyed, &h) == KILN_GF_ERR_MODE_DENIED,
          "dtor: mode denied fails");
    d.phase = KILN_GF_PHASE_OBSERVE;
    check(api->subscribe(777, &d, [](KilnGameFuncCall*, void*) {}, &destroyed, &h) == KILN_ERR_REVOKED,
          "dtor: revoked owner fails");
    host.fail_entry_install = true;
    check(api->subscribe(1, &d, [](KilnGameFuncCall*, void*) {}, &destroyed, &h) == KILN_ERR_UNAVAILABLE,
          "dtor: hook install failure fails");
    host.fail_entry_install = false;
    check(destroyed.load() == 0, "dtor: destroy_user NOT called on any failed subscribe");

    // Failed tap subscribe MUST NOT call destroy_user!
    KilnGameFuncTapDesc td{};
    td.size = sizeof(td);
    td.func_id = 0x00360001u;
    td.tap_index = 0;
    td.mode = KILN_GF_TAP_MODIFY;  // denied
    td.destroy_user = dtor;
    check(api->subscribe_tap(1, &td, [](KilnRegisters*, uintptr_t, void*) {}, &destroyed, &h) == KILN_GF_ERR_MODE_DENIED,
          "dtor: tap mode denied fails");
    check(destroyed.load() == 0, "dtor: destroy_user NOT called on failed subscribe_tap");

    // Successful subscribe -> unsubscribe calls destroy_user exactly once
    check(api->subscribe(1, &d, [](KilnGameFuncCall*, void*) {}, &destroyed, &h) == KILN_OK, "dtor: sub OK");
    check(destroyed.load() == 0, "dtor: not called while live");
    check(api->unsubscribe(h) == KILN_OK, "dtor: unsub OK");
    check(destroyed.load() == 1, "dtor: called exactly once on unsubscribe");

    // Successful tap subscribe -> revoke_owner calls destroy_user exactly once
    td.mode = KILN_GF_TAP_OBSERVE;
    check(api->subscribe_tap(2, &td, [](KilnRegisters*, uintptr_t, void*) {}, &destroyed, &h) == KILN_OK, "dtor: tap sub OK");
    check(api->revoke_owner(2) == 1, "dtor: revoke_owner removed 1");
    check(destroyed.load() == 2, "dtor: called exactly once on revoke_owner");

    // Multi-threaded TSan stress: concurrent dispatch + subscribe/unsubscribe/revoke/info/report_json/resolve_address
    std::atomic<int> live_dtors{0};
    std::atomic<int> total_created{0};
    std::atomic<int> magic_bad{0};
    std::atomic<bool> stop{false};

    auto payload_dtor = [](void* u) {
        auto* p = static_cast<TsanPayload*>(u);
        p->magic.store(TsanPayload::kDead, std::memory_order_release);
        p->dtor_counter->fetch_add(1, std::memory_order_acq_rel);
        delete p;
    };

    std::vector<std::thread> workers;
    // 4 dispatch threads hammering entry + tap + read queries
    for (int t = 0; t < 4; ++t) {
        workers.emplace_back([&, t] {
            for (int i = 0; i < 600; ++i) {
                KilnCallFrame cf{};
                cf.gpr[0] = static_cast<uint64_t>(t * 1000 + i);
                api->invoke_hook_for_test(0x00360001u, &cf, 0x1000);
                KilnRegisters rg{};
                rg.rcx = static_cast<uintptr_t>(i);
                api->trigger_tap_for_test(0x00360001u, 0, &rg, 0x2000);
                if ((i & 31) == 0) {
                    KilnGameFuncInfo fi{};
                    fi.size = sizeof(fi);
                    api->info(0x00360001u, &fi);
                    char buf[64];
                    size_t len = 0;
                    api->resolve_address(host.image_base + 0x10047, buf, sizeof(buf), &len);
                    (void)core.report_json_string();
                }
            }
        });
    }
    // 2 mutator threads subscribing / unsubscribing / revoking concurrently
    for (int m = 0; m < 2; ++m) {
        workers.emplace_back([&, m] {
            const KilnOwner base_owner = static_cast<KilnOwner>(100 + m * 50);
            for (int i = 0; i < 200; ++i) {
                auto* p1 = new TsanPayload();
                p1->dtor_counter = &live_dtors;
                total_created.fetch_add(1, std::memory_order_relaxed);
                KilnGameFuncSubDesc sd{};
                sd.size = sizeof(sd);
                sd.func_id = 0x00360001u;
                sd.phase = (i % 3 == 0) ? KILN_GF_PHASE_BEFORE : (i % 3 == 1) ? KILN_GF_PHASE_AFTER : KILN_GF_PHASE_OBSERVE;
                sd.priority = (i % 5) * 10;
                sd.destroy_user = payload_dtor;
                KilnHandle sh = 0;
                const KilnOwner own = base_owner + static_cast<KilnOwner>(i % 4);
                if (api->subscribe(own, &sd, [](KilnGameFuncCall*, void* u) {
                    auto* p = static_cast<TsanPayload*>(u);
                    if (p->magic.load(std::memory_order_acquire) != TsanPayload::kAlive) {
                        // Never happens if destroy_user waits for in-flight plans!
                        std::abort();
                    }
                }, p1, &sh) != KILN_OK) {
                    delete p1;
                }

                auto* p2 = new TsanPayload();
                p2->dtor_counter = &live_dtors;
                total_created.fetch_add(1, std::memory_order_relaxed);
                KilnGameFuncTapDesc tdesc{};
                tdesc.size = sizeof(tdesc);
                tdesc.func_id = 0x00360001u;
                tdesc.tap_index = 0;
                tdesc.mode = KILN_GF_TAP_OBSERVE;
                tdesc.destroy_user = payload_dtor;
                KilnHandle tsh = 0;
                if (api->subscribe_tap(own, &tdesc, [](KilnRegisters*, uintptr_t, void* u) {
                    auto* p = static_cast<TsanPayload*>(u);
                    if (p->magic.load(std::memory_order_acquire) != TsanPayload::kAlive) {
                        std::abort();
                    }
                }, p2, &tsh) != KILN_OK) {
                    delete p2;
                }

                if ((i & 3) == 0) {
                    api->revoke_owner(own);
                } else {
                    if (sh) api->unsubscribe(sh);
                    if (tsh) api->unsubscribe(tsh);
                }
            }
        });
    }
    for (auto& w : workers) w.join();
    stop.store(true);
    for (KilnOwner o = 100; o < 200; ++o) api->revoke_owner(o);
    check(magic_bad.load() == 0 && live_dtors.load() == total_created.load(),
          "tsan: all payloads destroyed exactly once after in-flight dispatches completed");
}

// ---- Test 7: resolve_address exact + tap + nearest-function offset + buffer rules -----------------------------------
void test_resolve_address() {
    MockHost host;
    host.side = KILN_SIDE_CLIENT;
    host.symbols["ui/GameUiFrame"] = host.image_base + 0x10000;
    host.symbols["preview/UiSlotHook"] = host.image_base + 0x10047;
    host.symbols["ui/ConfirmFrameInsert"] = host.image_base + 0x1069b;
    host.symbols["clientitems/UiDispatch"] = host.image_base + 0x12000;
    host.symbols["preview/RecordFrame"] = host.image_base + 0x15000;

    GameFunctionsCore core(host.make_env(false));
    const KilnGateFunctionsApi* api = core.table();
    if (!api) return;

    auto resolve = [&](uintptr_t addr, KilnResult* out_rc = nullptr) {
        char buf[128]{};
        size_t len = 0;
        const KilnResult rc = api->resolve_address(addr, buf, sizeof(buf), &len);
        if (out_rc) *out_rc = rc;
        return rc == KILN_OK ? std::string(buf, len) : std::string();
    };

    check(resolve(host.image_base + 0x10000) == "ui.gameUiFrame", "resolve: exact function address");
    check(resolve(host.image_base + 0x10047) == "ui.gameUiFrame#slotLoaded", "resolve: exact tap address");
    check(resolve(host.image_base + 0x1069b) == "ui.gameUiFrame#confirmInsert", "resolve: second tap exact address");
    // Exact function entry takes precedence over tap at the exact same address (ui.recordFrame vs ui.recordFrame#entry)
    check(resolve(host.image_base + 0x15000) == "ui.recordFrame", "resolve: function entry beats same-address tap");
    // Offset within < 0x4000 picks nearest preceding function
    check(resolve(host.image_base + 0x10120) == "ui.gameUiFrame+0x120", "resolve: offset inside first function");
    check(resolve(host.image_base + 0x12050) == "ui.dispatchCommand+0x50", "resolve: picks closest preceding function");
    // Outside window (>= 0x4000) or before all functions -> NOT_FOUND
    KilnResult rc = KILN_OK;
    check(resolve(host.image_base + 0x19000, &rc).empty() && rc == KILN_ERR_NOT_FOUND, "resolve: >= 0x4000 -> NOT_FOUND");
    check(resolve(host.image_base + 0x05000, &rc).empty() && rc == KILN_ERR_NOT_FOUND, "resolve: before all -> NOT_FOUND");
    check(resolve(0, &rc).empty() && rc == KILN_ERR_NOT_FOUND, "resolve: 0 -> NOT_FOUND");

    // Buffer rules: NULL+cap>0 -> INVALID_ARGUMENT; too small -> BUFFER_TOO_SMALL + NUL-truncated + full out_len
    size_t len = 0;
    check(api->resolve_address(host.image_base + 0x10000, nullptr, 8, &len) == KILN_ERR_INVALID_ARGUMENT,
          "resolve: null buf with cap>0 -> INVALID_ARGUMENT");
    check(api->resolve_address(host.image_base + 0x10000, nullptr, 0, &len) == KILN_ERR_BUFFER_TOO_SMALL && len == 14,
          "resolve: null buf with cap=0 returns full len");
    char small[5]{};
    check(api->resolve_address(host.image_base + 0x10000, small, sizeof(small), &len) == KILN_ERR_BUFFER_TOO_SMALL &&
              len == 14 && std::string(small) == "ui.g",
          "resolve: small buf truncated + NUL-terminated + full out_len");
}

// ---- Test 8: compat_overlaps.cpp gameFunction propagation -----------------------------------------------------------
void test_compat_overlaps_game_function() {
    using namespace kiln::compat;
    ojson dest = {{"module", "xhl-core.dll"}, {"offset", "0x2a0"}, {"address", "0x7ff000001000"}, {"own", false}};
    ojson link = {{"owner", "service:kiln-ui.dll"}, {"kind", "typed"}, {"priority", 0}, {"label", "ui/GameUiFrame"}};

    // With gameFunction on foreignBefore
    ojson t_with = {{"rva", "0x10000"}, {"symbol", "ui/GameUiFrame"}, {"label", "ui/GameUiFrame"},
                    {"gameFunction", "ui.gameUiFrame"},
                    {"links", ojson::array({link})}, {"foreignBefore", dest}, {"foreignOver", nullptr}};
    // With gameFunction on foreignOver
    ojson t_over = {{"rva", "0x20000"}, {"symbol", "combat/DamageFinal"}, {"label", "combat/DamageFinal"},
                    {"gameFunction", "combat.applyDamage#damageFinal"},
                    {"links", ojson::array({{{"owner", "service:kiln-combat.dll"}, {"kind", "mid"}, {"priority", 0}, {"label", "combat/DamageFinal"}}})},
                    {"foreignBefore", nullptr}, {"foreignOver", dest}};
    // Without gameFunction: must stay bit-for-bit identical to legacy format!
    ojson t_plain = {{"rva", "0x30000"}, {"symbol", "chat/ChatLogAdd"}, {"label", "chat/ChatLogAdd"},
                     {"links", ojson::array({{{"owner", "service:kiln-chat.dll"}, {"kind", "raw"}, {"priority", 0}, {"label", "chat/ChatLogAdd"}}})},
                     {"foreignBefore", dest}, {"foreignOver", nullptr}};

    ojson map = {{"targets", ojson::array({t_with, t_over, t_plain})}, {"foreign", ojson::array()}};
    const ojson overlaps = compute_overlaps(map, {}, {});
    check(overlaps.size() == 3, "compat_overlaps: 3 overlaps produced");
    if (overlaps.size() == 3) {
        check(overlaps[0].contains("gameFunction") && overlaps[0]["gameFunction"] == "ui.gameUiFrame",
              "compat_overlaps: foreign-before copies gameFunction");
        const std::string m0 = overlaps[0]["message"].get<std::string>();
        check(m0.find("ui.gameUiFrame") != std::string::npos && m0.find("chained over it.") != std::string::npos,
              "compat_overlaps: foreign-before message names gameFunction cleanly: " + m0);

        check(overlaps[1].contains("gameFunction") && overlaps[1]["gameFunction"] == "combat.applyDamage#damageFinal",
              "compat_overlaps: foreign-over copies gameFunction");
        const std::string m1 = overlaps[1]["message"].get<std::string>();
        check(m1.find("combat.applyDamage#damageFinal") != std::string::npos &&
                  m1.find("cannot tell if its hook still runs.") != std::string::npos,
              "compat_overlaps: foreign-over message names gameFunction cleanly: " + m1);

        check(!overlaps[2].contains("gameFunction"), "compat_overlaps: plain target has no gameFunction field");
        const std::string m2 = overlaps[2]["message"].get<std::string>();
        check(m2.rfind("xhl-core.dll+0x2a0 hooked the function before Kiln did; Kiln's chat/ChatLogAdd (kiln-chat) chained over it.", 0) == 0,
              "compat_overlaps: plain target message bit-for-bit identical: " + m2);
    }
}

// ---- Test 9: Generated game_functions.g.h typed bindings end-to-end -------------------------------------------------

// The same before callback and named entries a native mod uses. No game or controller thread.
// The address-only create and the move at the render sync point call these host stand-ins.
struct StageScene {
    uint32_t live = 0;
    int made = 0, moved = 0, styled = 0, removed = 0;
};
uint32_t* stage_create(uint32_t* out, void* scene, const void* id, const void* transform, const void* settings) {
    auto& s = *static_cast<StageScene*>(scene);
    if (id && transform && settings && !s.live) ++s.made, s.live = *out = 71;
    return out;
}
void stage_move(void* scene, uint32_t handle, const void* transform) {
    auto& s = *static_cast<StageScene*>(scene);
    if (handle && s.live == handle && transform) ++s.moved;
}

void test_render_stage_effects() {
    namespace gf = kiln::gate::functions;
    MockHost host;
    host.side = KILN_SIDE_CLIENT;
    host.threads[KILN_GF_THREAD_RENDER] = true;
    host.threads[KILN_GF_THREAD_CLIENT_MAIN] = false;
    const auto make = reinterpret_cast<uintptr_t>(&stage_create);
    const auto move = reinterpret_cast<uintptr_t>(&stage_move);
    host.image_base = std::min(make, move) - 0x10000;
    host.symbols[gf::render::instanceStage::kSymbol] = host.image_base + 0x1000;
    host.symbols[gf::vfx::createInstance::kSymbol] = make;
    host.symbols[gf::vfx::setTransform::kSymbol] = move;
    host.symbols[gf::vfx::setSettings::kSymbol] = host.image_base + 0x2000;
    host.symbols[gf::vfx::destroyInstance::kSymbol] = host.image_base + 0x3000;
    GameFunctionsCore core(host.make_env(true));
    gf::bind(core.table());
    StageScene scene;
    struct Renderer { StageScene* manager; } renderer{&scene};
    int frames = 0, visits = 0;
    std::string order;
    {
        auto stage = gf::render::instanceStage::set_fake([&](void* view) {
            check(view == &renderer, "stage: original gets the renderer");
            ++frames;
            order += 'G';
        });
        auto style = gf::vfx::setSettings::set_fake([&](void* p, uint32_t id, const void* settings) {
            if (p == &scene && scene.live == id && settings) ++scene.styled;
        });
        auto destroy = gf::vfx::destroyInstance::set_fake([&](void* p, uint32_t id) {
            if (p == &scene && id && scene.live == id) ++scene.removed, scene.live = 0;
        });
        uint8_t guid[16]{1}, transform[56]{}, settings[72]{};
        uint32_t handle = 0;
        auto create = reinterpret_cast<decltype(&stage_create)>(gf::vfx::createInstance::address());
        auto reposition = reinterpret_cast<decltype(&stage_move)>(gf::vfx::setTransform::address());
        check(create == &stage_create && reposition == &stage_move, "stage: named native entries resolve");
        auto second = gf::render::instanceStage::before(12, [&](gf::render::instanceStage::BeforeEvent&) {
            order += 'B';
        }, 0);
        auto first = gf::render::instanceStage::before(11, [&](gf::render::instanceStage::BeforeEvent& e) {
            order += 'A';
            ++visits;
            auto* manager = static_cast<Renderer*>(e.scene)->manager;
            if (visits == 1 && create) create(&handle, manager, guid, transform, settings);
            if (visits == 2 && reposition) {
                reposition(manager, handle, transform);
                check(gf::vfx::setSettings::call(11, manager, handle, settings).ok(), "stage: update light settings");
            }
            if (visits == 3)
                check(gf::vfx::destroyInstance::call(11, manager, handle).ok(), "stage: destroy the effect");
        }, 10);
        check(stage && style && destroy && first && second, "stage: two native owners share the entry");
        for (int i = 0; i < 3; ++i)
            check(gf::render::instanceStage::invoke_for_test(&renderer).ok(), "stage: frame runs");
        check(order == "ABGABGABG" && visits == 3 && frames == 3, "stage: once per frame per owner before the game");
        check(scene.made == 1 && scene.moved == 1 && scene.styled == 1 && scene.removed == 1 && !scene.live,
              "stage: create, move, restyle, remove on this renderer's manager");
        check(core.revoke_owner(11) == 1 && gf::render::instanceStage::invoke_for_test(&renderer).ok() &&
              visits == 3 && frames == 4 && order == "ABGABGABGBG", "stage: removal leaves the other owner and game");
    }
    gf::bind(nullptr);
}
void test_generated_bindings_e2e() {
    namespace gf = kiln::gate::functions;
    MockHost host;
    host.side = KILN_SIDE_CLIENT;
    host.symbols["ui/GameUiFrame"] = host.image_base + 0x10000;
    host.symbols["preview/UiSlotHook"] = host.image_base + 0x10047;
    host.symbols["items/EquipItem"] = host.image_base + 0x50000;
    host.symbols["combat/ApplyDamage"] = host.image_base + 0x70000;
    host.symbols["combat/DamageHit"] = host.image_base + 0x70100;

    GameFunctionsCore core(host.make_env(true));
    gf::bind(core.table());
    check(gf::bound() == core.table(), "bindings: bind/bound");
    check(gf::ui::gameUiFrame::is_resolved() && gf::ui::gameUiFrame::address() == host.image_base + 0x10000,
          "bindings: ui::gameUiFrame::is_resolved/address");
    check(gf::ui::gameUiFrame::tap_slotLoaded::is_resolved() &&
              gf::ui::gameUiFrame::tap_slotLoaded::address() == host.image_base + 0x10047,
          "bindings: tap_slotLoaded::is_resolved/address");
    check(!gf::ui::gameUiFrame::tap_confirmInsert::is_resolved() &&
              gf::ui::gameUiFrame::tap_confirmInsert::address() == 0,
          "bindings: unresolved tap_confirmInsert::is_resolved/address");

    // 9a) ui::gameUiFrame before/after/observe + tap_slotLoaded
    int saw_before = 0, saw_after = 0, saw_obs = 0;
    void* fake_seen_ui = nullptr;
    {
        auto fake = gf::ui::gameUiFrame::set_fake([&](void* uiSystem, void* arg2) {
            fake_seen_ui = uiSystem;
            check(arg2 == reinterpret_cast<void*>(0x200), "bindings: gameUiFrame fake arg2");
        });
        auto sb = gf::ui::gameUiFrame::before(1, [&](gf::ui::gameUiFrame::BeforeEvent& ev) {
            ++saw_before;
            check(ev.uiSystem == reinterpret_cast<void*>(0x100), "bindings: before uiSystem");
            ev.uiSystem = reinterpret_cast<void*>(0x101);  // mutate arg -> flushed to frame!
        }, 100);
        auto sa = gf::ui::gameUiFrame::after(1, [&](gf::ui::gameUiFrame::AfterEvent& ev) {
            ++saw_after;
            check(ev.uiSystem == reinterpret_cast<void*>(0x101), "bindings: after sees mutated arg");
        }, 100);
        auto so = gf::ui::gameUiFrame::observe(2, [&](const gf::ui::gameUiFrame::Event& ev) {
            ++saw_obs;
            check(ev.caller() == 0x7777 && !ev.cancelled(), "bindings: observe caller & !cancelled");
        }, 0, 0, "ui.values/GemForgeFrame");
        check(fake && sb && sa && so, "bindings: all RAII handles OK");
        const json rep_lbl = json::parse(core.report_json_string());
        bool saw_custom_lbl = false;
        for (const auto& f : rep_lbl["functions"]) {
            if (f.value("id", "") == "ui.gameUiFrame") {
                for (const auto& s : f["subscribers"]) {
                    if (s.value("label", "") == "ui.values/GemForgeFrame") saw_custom_lbl = true;
                }
            }
        }
        check(saw_custom_lbl, "bindings: custom label propagated to report_json");
        const auto res = gf::ui::gameUiFrame::invoke_for_test(reinterpret_cast<void*>(0x100),
                                                              reinterpret_cast<void*>(0x200), 0x7777);
        check(res.ok() && saw_before == 1 && saw_after == 1 && saw_obs == 1 &&
                  fake_seen_ui == reinterpret_cast<void*>(0x101),
              "bindings: ui::gameUiFrame full typed chain ran");
    }
    // RAII destructors unsubscribed cleanly
    KilnGameFuncInfo fi{};
    fi.size = sizeof(fi);
    check(core.info(gf::ui::gameUiFrame::kStableId, &fi) == KILN_OK && fi.subscriber_count == 0,
          "bindings: Subscription RAII unsubscribed on scope exit");

    // 9b) items::equipItem call + ScopedFake + cancel with return value
    {
        int fake_count = 0;
        auto fake = gf::items::equipItem::set_fake([&](void* out, void* tx, uint64_t slot, uint8_t eq) -> void* {
            ++fake_count;
            check(tx == reinterpret_cast<void*>(0x55) && slot == 7 && eq == 3, "bindings: equipItem fake args");
            return out;
        });
        auto r = gf::items::equipItem::call(1, reinterpret_cast<void*>(0x900), reinterpret_cast<void*>(0x55), 7, 3);
        check(r.ok() && r.value == reinterpret_cast<void*>(0x900) && fake_count == 1,
              "bindings: items::equipItem::call through ScopedFake");

        auto bc = gf::items::equipItem::before(2, [&](gf::items::equipItem::BeforeEvent& ev) {
            ev.cancel(reinterpret_cast<void*>(0xBEEF));
        });
        void* obs_res = nullptr;
        bool obs_cancelled = false;
        auto ob = gf::items::equipItem::observe(3, [&](const gf::items::equipItem::Event& ev) {
            obs_res = ev.result();
            obs_cancelled = ev.cancelled();
        });
        auto r2 = gf::items::equipItem::invoke_for_test(reinterpret_cast<void*>(0x900),
                                                        reinterpret_cast<void*>(0x55), 7, 3);
        check(r2.ok() && r2.value == reinterpret_cast<void*>(0xBEEF) && fake_count == 1 &&
                  obs_cancelled && obs_res == reinterpret_cast<void*>(0xBEEF),
              "bindings: items::equipItem before.cancel(val) skipped fake and delivered result");
    }

    // 9c) combat::applyDamage::tap_damageHit typed float/int/ptr register decoding
    {
        int32_t got_hit = 0;
        void* got_rbp = nullptr;
        float got_crit = 0.0f, got_factor = 0.0f, got_wpn = 0.0f, got_stat = 0.0f;
        uintptr_t got_caller = 0;
        auto st = gf::combat::applyDamage::tap_damageHit::observe(
            1, [&](const gf::combat::applyDamage::tap_damageHit::Event& ev) {
                got_hit = ev.hitSum;
                got_rbp = ev.frameBase;
                got_crit = ev.critChance;
                got_factor = ev.critFactor;
                got_wpn = ev.weaponScale;
                got_stat = ev.statScale;
                got_caller = ev.caller;
            });
        check(st.ok(), "bindings: tap_damageHit observe subscribed");
        KilnRegisters regs{};
        regs.rax = 0xFFFF000000000000ull | static_cast<uint32_t>(420);  // upper 32 bits garbage, eax = 420
        regs.rbp = 0x12345678u;
        const float f11 = 0.25f, f13 = 1.5f, f14 = 2.0f, f15 = 1.25f;
        std::memcpy(regs.xmm11.bytes, &f11, 4);
        std::memcpy(regs.xmm13.bytes, &f13, 4);
        std::memcpy(regs.xmm14.bytes, &f14, 4);
        std::memcpy(regs.xmm15.bytes, &f15, 4);
        check(gf::combat::applyDamage::tap_damageHit::trigger_for_test(regs, 0xCAFE) == KILN_OK,
              "bindings: tap_damageHit trigger_for_test");
        check(got_hit == 420 && got_rbp == reinterpret_cast<void*>(0x12345678u) &&
                  got_crit == 0.25f && got_factor == 1.5f && got_wpn == 2.0f && got_stat == 1.25f &&
                  got_caller == 0xCAFE,
              "bindings: tap_damageHit decoded eax, rbp, xmm11/13/14/15, caller");
    }

    gf::bind(nullptr);
}

// ---- Test 10: Re-entrancy, fault frame restoration, in_original flag, destroy_user re-entry, side symbol priority ---
void test_reentrancy_fault_recovery_and_edge_cases() {
    static const FuncDesc kEdgeFuncs[] = {
        {"test.reentrant", "Reentrant Fn", "test/Reentrant", "test.cap", 0x00990010u,
         KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY, KILN_GF_STABILITY_ADVANCED,
         KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER |
             KILN_GF_MODE_CANCEL | KILN_GF_MODE_OVERRIDE,
         2u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
        {"test.sharedServer", "Shared Server", "test/SharedSym", "", 0x00990011u,
         KILN_GF_SIDE_SERVER, KILN_GF_THREAD_ANY, KILN_GF_STABILITY_SERVICE,
         KILN_GF_MODE_OBSERVE, 0u, 0u, KILN_SIG_VOID, 0u, false, nullptr, 0u},
        {"test.sharedClient", "Shared Client", "test/SharedSym", "", 0x00990012u,
         KILN_GF_SIDE_CLIENT, KILN_GF_THREAD_ANY, KILN_GF_STABILITY_SERVICE,
         KILN_GF_MODE_OBSERVE, 0u, 0u, KILN_SIG_VOID, 0u, false, nullptr, 0u},
    };

    // 10a) Side-aware find_by_symbol / resolve_symbol_label when server and client entries share a symbol
    {
        MockHost chost;
        chost.side = KILN_SIDE_CLIENT;
        chost.symbols["test/SharedSym"] = chost.image_base + 0x40000;
        GameFunctionsCore ccore(chost.make_env(false), kEdgeFuncs, 3);
        KilnGameFuncInfo fi{};
        fi.size = sizeof(fi);
        check(ccore.find_by_symbol(KilnStr{"test/SharedSym", 14}, &fi) == KILN_OK &&
                  std::string(fi.id) == "test.sharedClient" && fi.state == KILN_GF_STATE_RESOLVED,
              "edge: client find_by_symbol picks client entry over earlier server entry");
        check(ccore.resolve_symbol_label("test/SharedSym") == "test.sharedClient",
              "edge: client resolve_symbol_label picks client entry");
    }

    // 10b) Recursive override + call_original nesting + in_original flag + invoke_hook_for_test without fake
    MockHost host;
    host.side = KILN_SIDE_CLIENT;
    host.symbols["test/Reentrant"] = host.image_base + 0x45000;
    auto env = host.make_env(false);
    // Simulate live kiln-core call_original_frame rejecting frames with reserved == 0
    env.call_original_frame = [](void*, KilnCallFrame* f) -> KilnResult {
        return (f && f->reserved) ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
    };

    GameFunctionsCore core(env, kEdgeFuncs, 3);
    const KilnGateFunctionsApi* api = core.table();

    // invoke_hook_for_test with no fake must return KILN_OK even when live call_original_frame rejects reserved==0
    KilnCallFrame nf{};
    check(api->invoke_hook_for_test(0x00990010u, &nf, 0) == KILN_OK,
          "edge: invoke_hook_for_test without fake returns KILN_OK");

    // Recursive override + call_original (depth 2 -> 1 -> 0)
    struct RecState {
        const KilnGateFunctionsApi* api;
        int depth_seen = 0;
    } rs{api, 0};
    KilnHandle fh = 0;
    check(api->set_fake(0x00990010u, [](KilnCallFrame* f, void* u) -> KilnResult {
        auto* r = static_cast<RecState*>(u);
        if (f->gpr[0] > 0) {
            KilnCallFrame inner{};
            inner.gpr[0] = f->gpr[0] - 1;
            check(r->api->invoke_hook_for_test(0x00990010u, &inner, 0) == KILN_OK, "reentrant: inner invoke OK");
            f->rax = inner.rax + 10;
        } else {
            f->rax = 1;
        }
        return KILN_OK;
    }, &rs, &fh) == KILN_OK, "reentrant: set_fake");

    KilnGameFuncSubDesc d{};
    d.size = sizeof(d);
    d.func_id = 0x00990010u;
    d.phase = KILN_GF_PHASE_OVERRIDE;
    KilnHandle h_rec = 0;
    check(api->subscribe(1, &d, [](KilnGameFuncCall* c, void* u) {
        auto* r = static_cast<RecState*>(u);
        ++r->depth_seen;
        check(r->api->call_original(c) == KILN_OK, "reentrant: call_original OK");
        c->frame->rax += 1;  // +1 at each recursion level
    }, &rs, &h_rec) == KILN_OK, "reentrant: subscribe override");

    KilnCallFrame rf{};
    rf.gpr[0] = 2;  // depth 2: ((1+1)+10+1)+10+1 = 24
    check(api->invoke_hook_for_test(0x00990010u, &rf, 0) == KILN_OK, "reentrant: outer invoke OK");
    check(rs.depth_seen == 3 && rf.rax == 24 && host.saw_in_orig_false,
          "reentrant: 3 nested override/call_original levels produced exact result (24)");
    check(api->unsubscribe(h_rec) == KILN_OK, "reentrant: unsubscribe");

    // 10c) Override faults AFTER call_original: original return value is restored (not corrupted)!
    struct PostFault {
        const KilnGateFunctionsApi* api;
        int orig_runs = 0;
    } pf{api, 0};
    check(api->clear_fake(fh) == KILN_OK, "post-fault: clear_fake");
    check(api->set_fake(0x00990010u, [](KilnCallFrame* f, void* u) -> KilnResult {
        ++static_cast<PostFault*>(u)->orig_runs;
        f->rax = 0x123456ull;
        return KILN_OK;
    }, &pf, &fh) == KILN_OK, "post-fault: set_fake");
    KilnHandle h_pf = 0;
    check(api->subscribe(1, &d, [](KilnGameFuncCall* c, void* u) {
        auto* p = static_cast<PostFault*>(u);
        p->api->call_original(c);
        c->frame->rax = 0xDEADBEEFull;  // corrupt before faulting!
    }, &pf, &h_pf) == KILN_OK, "post-fault: sub override");
    host.fault_after_sub_user = &pf;
    KilnCallFrame pff{};
    check(api->invoke_hook_for_test(0x00990010u, &pff, 0) == KILN_OK, "post-fault: invoke");
    host.fault_after_sub_user = nullptr;
    check(pf.orig_runs == 1 && pff.rax == 0x123456ull,
          "post-fault: override faulting after call_original restored original rax and did NOT re-run original");

    // 10d) Faulting BEFORE restores mutated gpr[0]; faulting AFTER restores mutated rax!
    int bad_before_tag = 0, bad_after_tag = 0;
    d.phase = KILN_GF_PHASE_BEFORE;
    KilnHandle h_bb = 0, h_ba = 0;
    check(api->subscribe(1, &d, [](KilnGameFuncCall* c, void*) {
        c->frame->gpr[0] = 0xBAD0ull;
    }, &bad_before_tag, &h_bb) == KILN_OK, "fault-restore: sub bad before");
    host.fault_after_sub_user = &bad_before_tag;
    KilnCallFrame fbf{};
    fbf.gpr[0] = 42;
    check(api->invoke_hook_for_test(0x00990010u, &fbf, 0) == KILN_OK, "fault-restore: invoke bad before");
    host.fault_after_sub_user = nullptr;
    check(fbf.gpr[0] == 42, "fault-restore: faulting before restored gpr[0] to 42");

    d.phase = KILN_GF_PHASE_AFTER;
    check(api->subscribe(1, &d, [](KilnGameFuncCall* c, void*) {
        c->frame->rax = 0xBAD1ull;
    }, &bad_after_tag, &h_ba) == KILN_OK, "fault-restore: sub bad after");
    host.fault_after_sub_user = &bad_after_tag;
    KilnCallFrame faf{};
    check(api->invoke_hook_for_test(0x00990010u, &faf, 0) == KILN_OK, "fault-restore: invoke bad after");
    host.fault_after_sub_user = nullptr;
    check(faf.rax == 0x123456ull, "fault-restore: faulting after restored rax to 0x123456");

    // 10e) destroy_user re-entering subscribe() & unsubscribe() must NEVER deadlock on mu_ or install_mu_!
    struct ReenterDtor {
        const KilnGateFunctionsApi* api;
        bool ran = false;
        KilnHandle nested_h = 0;
    } rd{api, false, 0};
    d.phase = KILN_GF_PHASE_OBSERVE;
    d.destroy_user = [](void* u) {
        auto* r = static_cast<ReenterDtor*>(u);
        r->ran = true;
        KilnGameFuncSubDesc nd{};
        nd.size = sizeof(nd);
        nd.func_id = 0x00990010u;
        nd.phase = KILN_GF_PHASE_OBSERVE;
        if (r->api->subscribe(2, &nd, [](KilnGameFuncCall*, void*) {}, nullptr, &r->nested_h) == KILN_OK) {
            r->api->unsubscribe(r->nested_h);
        }
    };
    KilnHandle h_rd = 0;
    check(api->subscribe(1, &d, [](KilnGameFuncCall*, void*) {}, &rd, &h_rd) == KILN_OK, "dtor-reenter: sub");
    check(api->unsubscribe(h_rd) == KILN_OK && rd.ran && rd.nested_h != 0,
          "dtor-reenter: destroy_user called subscribe+unsubscribe with zero deadlock");
}

// ---- Test 11: Unwind-safe AFTER dispatch when original or override::call_original throws ----------------------------
void test_after_unwind_safety() {
    static const FuncDesc kUnwindFuncs[] = {
        {"test.unwindable", "Unwindable Fn", "test/Unwindable", "", 0x00990020u,
         KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY, KILN_GF_STABILITY_ADVANCED,
         KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER |
             KILN_GF_MODE_CANCEL | KILN_GF_MODE_OVERRIDE,
         1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
    };
    struct UnwindEx {
        int code = 0;
    };

    MockHost host;
    host.side = KILN_SIDE_CLIENT;
    host.symbols["test/Unwindable"] = host.image_base + 0x48000;
    GameFunctionsCore core(host.make_env(false), kUnwindFuncs, 1);
    const KilnGateFunctionsApi* api = core.table();
    if (!api) return;

    std::vector<std::string> log;
    struct TagCtx {
        std::vector<std::string>* log;
        const char* tag;
    };
    auto log_cb = [](KilnGameFuncCall*, void* u) {
        auto* t = static_cast<TagCtx*>(u);
        t->log->push_back(t->tag);
    };

    TagCtx b110{&log, "B110"}, b50a{&log, "B50a"}, b50b{&log, "B50b"}, b10{&log, "B10"};
    TagCtx a110{&log, "A110"}, a50a{&log, "A50a"}, a50b{&log, "A50b"}, a10{&log, "A10"};
    TagCtx o1{&log, "O1"};

    auto sub = [&](uint32_t phase, int32_t prio, TagCtx* ctx) {
        KilnGameFuncSubDesc d{};
        d.size = sizeof(d);
        d.func_id = 0x00990020u;
        d.phase = phase;
        d.priority = prio;
        KilnHandle h = 0;
        check(api->subscribe(1, &d, log_cb, ctx, &h) == KILN_OK && h != 0,
              std::string("unwind: sub ") + ctx->tag);
        return h;
    };

    sub(KILN_GF_PHASE_BEFORE, 110, &b110);
    sub(KILN_GF_PHASE_BEFORE, 50, &b50a);
    sub(KILN_GF_PHASE_BEFORE, 50, &b50b);
    sub(KILN_GF_PHASE_BEFORE, 10, &b10);
    // Subscribe AFTER out of priority order, with A50a before A50b to test LIFO (A10 -> A50b -> A50a -> A110).
    sub(KILN_GF_PHASE_AFTER, 110, &a110);
    sub(KILN_GF_PHASE_AFTER, 50, &a50a);
    sub(KILN_GF_PHASE_AFTER, 50, &a50b);
    sub(KILN_GF_PHASE_AFTER, 10, &a10);
    sub(KILN_GF_PHASE_OBSERVE, 0, &o1);

    // 11a) Direct run_original throws -> all AFTER subscribers run in LIFO order before exception propagates.
    struct FakeState {
        std::vector<std::string>* log;
        bool should_throw;
    } fstate{&log, true};
    KilnHandle fh = 0;
    check(api->set_fake(0x00990020u, [](KilnCallFrame* f, void* u) -> KilnResult {
        auto* s = static_cast<FakeState*>(u);
        if (s->should_throw) {
            s->log->push_back("ORIG_THROW");
            throw UnwindEx{42};
        }
        s->log->push_back("ORIG_OK");
        f->rax = 777;
        return KILN_OK;
    }, &fstate, &fh) == KILN_OK, "unwind: set_fake");

    KilnCallFrame frame{};
    int caught = 0;
    try {
        (void)api->invoke_hook_for_test(0x00990020u, &frame, 0);
    } catch (const UnwindEx& ex) {
        caught = ex.code;
    }
    const std::vector<std::string> want_direct = {
        "B110", "B50a", "B50b", "B10", "ORIG_THROW", "A10", "A50b", "A50a", "A110"};
    check(caught == 42, "unwind: direct original exception propagated to caller");
    check(log == want_direct, "unwind: direct throw ran ALL AFTER in exact LIFO (priority ASC, seq DESC) and skipped OBSERVE");

    // 11b) Active override's call_original throws -> OrigScope unwinds AND all AFTER run in LIFO before propagation.
    log.clear();
    struct OvUnwind {
        const KilnGateFunctionsApi* api;
        std::vector<std::string>* log;
    } ov_ctx{api, &log};
    KilnGameFuncSubDesc ovd{};
    ovd.size = sizeof(ovd);
    ovd.func_id = 0x00990020u;
    ovd.phase = KILN_GF_PHASE_OVERRIDE;
    KilnHandle hov = 0;
    check(api->subscribe(2, &ovd, [](KilnGameFuncCall* c, void* u) {
        auto* o = static_cast<OvUnwind*>(u);
        o->log->push_back("OV_ENTER");
        (void)o->api->call_original(c);
        o->log->push_back("OV_EXIT");
    }, &ov_ctx, &hov) == KILN_OK, "unwind: subscribe override");

    caught = 0;
    try {
        (void)api->invoke_hook_for_test(0x00990020u, &frame, 0);
    } catch (const UnwindEx& ex) {
        caught = ex.code;
    }
    const std::vector<std::string> want_ov = {
        "B110", "B50a", "B50b", "B10", "OV_ENTER", "ORIG_THROW", "A10", "A50b", "A50a", "A110"};
    check(caught == 42, "unwind: override call_original exception propagated to caller");
    check(log == want_ov, "unwind: override throw ran ALL AFTER in exact LIFO and skipped OV_EXIT/OBSERVE");

    // 11c) Subsequent normal call still runs cleanly once (OrigScope unwound cleanly, AFTER runs exactly once before OBSERVE).
    log.clear();
    fstate.should_throw = false;
    check(api->invoke_hook_for_test(0x00990020u, &frame, 0) == KILN_OK && frame.rax == 777,
          "unwind: subsequent normal call succeeds");
    const std::vector<std::string> want_ok = {
        "B110", "B50a", "B50b", "B10", "OV_ENTER", "ORIG_OK", "OV_EXIT", "A10", "A50b", "A50a", "A110", "O1"};
    check(log == want_ok, "unwind: subsequent normal call runs AFTER exactly once then OBSERVE");

    // 11d) Inner AFTER subscriber throws a C++ exception during ~AfterGuard() unwind: must be isolated and faulted
    // without calling std::terminate or skipping outer AFTER subscribers.
    log.clear();
    fstate.should_throw = true;
    struct AfterThrowCtx {
        std::vector<std::string>* log;
        const char* tag;
    } bad_after_unwind{&log, "A25_THROW"};
    KilnGameFuncSubDesc bad_d{};
    bad_d.size = sizeof(bad_d);
    bad_d.func_id = 0x00990020u;
    bad_d.phase = KILN_GF_PHASE_AFTER;
    bad_d.priority = 25;
    KilnHandle h_bad_unwind = 0;
    check(api->subscribe(3, &bad_d, [](KilnGameFuncCall* c, void* u) {
        auto* t = static_cast<AfterThrowCtx*>(u);
        t->log->push_back(t->tag);
        c->frame->rax = 0xBADCAFEull;
        throw UnwindEx{99};
    }, &bad_after_unwind, &h_bad_unwind) == KILN_OK && h_bad_unwind != 0, "unwind: sub throwing AFTER");

    caught = 0;
    try {
        (void)api->invoke_hook_for_test(0x00990020u, &frame, 0);
    } catch (const UnwindEx& ex) {
        caught = ex.code;
    }
    const std::vector<std::string> want_after_throw_unwind = {
        "B110", "B50a", "B50b", "B10", "OV_ENTER", "ORIG_THROW", "A10", "A25_THROW", "A50b", "A50a", "A110"};
    check(caught == 42, "unwind: throwing AFTER inside ~AfterGuard still propagates original exception (no std::terminate)");
    check(log == want_after_throw_unwind,
          "unwind: throwing AFTER was isolated so outer AFTER subscribers (A50b, A50a, A110) all ran in LIFO order");

    // 11e) Inner AFTER subscriber throws a C++ exception on normal return: faulted, rax restored, outer AFTER + OBSERVE run.
    log.clear();
    fstate.should_throw = false;
    AfterThrowCtx bad_after_normal{&log, "A25_NORM_THROW"};
    KilnHandle h_bad_norm = 0;
    check(api->subscribe(3, &bad_d, [](KilnGameFuncCall* c, void* u) {
        auto* t = static_cast<AfterThrowCtx*>(u);
        t->log->push_back(t->tag);
        c->frame->rax = 0xDEADC0DEull;
        throw UnwindEx{88};
    }, &bad_after_normal, &h_bad_norm) == KILN_OK && h_bad_norm != 0, "unwind: sub normal-path throwing AFTER");

    frame = {};
    check(api->invoke_hook_for_test(0x00990020u, &frame, 0) == KILN_OK && frame.rax == 777,
          "unwind: normal-path throwing AFTER isolated and rax restored to 777");
    const std::vector<std::string> want_after_throw_norm = {
        "B110", "B50a", "B50b", "B10", "OV_ENTER", "ORIG_OK", "OV_EXIT", "A10", "A25_NORM_THROW", "A50b", "A50a",
        "A110", "O1"};
    check(log == want_after_throw_norm,
          "unwind: normal-path throwing AFTER did not skip outer AFTER subscribers or OBSERVE");

    // 11f) BEFORE cancels call: original/override skipped; AFTER runs exactly once with KILN_GF_CALL_CANCELLED set, but
    // only for subscribers the call reached: owner 4 (its BEFORE cancelled), not owner 1 (its BEFOREs never ran).
    log.clear();
    struct CancelCheck {
        std::vector<std::string>* log;
        int after_cancelled_hits = 0;
    } cancel_ctx{&log, 0};
    KilnGameFuncSubDesc cd{};
    cd.size = sizeof(cd);
    cd.func_id = 0x00990020u;
    cd.phase = KILN_GF_PHASE_BEFORE;
    cd.priority = 200;
    KilnHandle h_cancel = 0;
    check(api->subscribe(4, &cd, [](KilnGameFuncCall* c, void* u) {
        static_cast<CancelCheck*>(u)->log->push_back("B200_CANCEL");
        c->flags |= KILN_GF_CALL_CANCELLED;
        c->frame->rax = 555;
    }, &cancel_ctx, &h_cancel) == KILN_OK, "unwind: sub cancel before");
    KilnGameFuncSubDesc acd{};
    acd.size = sizeof(acd);
    acd.func_id = 0x00990020u;
    acd.phase = KILN_GF_PHASE_AFTER;
    acd.priority = 200;
    KilnHandle h_ac = 0;
    check(api->subscribe(4, &acd, [](KilnGameFuncCall* c, void* u) {
        auto* cc = static_cast<CancelCheck*>(u);
        if ((c->flags & KILN_GF_CALL_CANCELLED) != 0) ++cc->after_cancelled_hits;
        cc->log->push_back("A200");
    }, &cancel_ctx, &h_ac) == KILN_OK, "unwind: sub cancel after");

    frame = {};
    check(api->invoke_hook_for_test(0x00990020u, &frame, 0) == KILN_OK && frame.rax == 555,
          "unwind: cancelled call returns cancel rax 555");
    const std::vector<std::string> want_cancel = {"B200_CANCEL", "A200", "O1"};
    check(cancel_ctx.after_cancelled_hits == 1 && log == want_cancel,
          "unwind: cancelled call runs the reached AFTER exactly once with KILN_GF_CALL_CANCELLED set");
}

// ---- Test 12: call_ex (BYPASS_ALL and DOWNSTREAM), validation, cancel, unwind, override, and generated helpers ------
void test_call_ex_bypass_and_downstream() {
    static const FuncDesc kCallExFuncs[] = {
        {"test.callExSvc", "CallEx Service Fn", "test/CallExSvc", "test.callex", 0x00990030u,
         KILN_GF_SIDE_SERVER, KILN_GF_THREAD_SERVER_TICK, KILN_GF_STABILITY_SERVICE,
         KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER |
             KILN_GF_MODE_CANCEL | KILN_GF_MODE_OVERRIDE,
         5u, 1u, KILN_SIG_U64, 8u, false, nullptr, 0u},
        {"test.callExAdv", "CallEx Advanced Fn", "test/CallExAdv", "", 0x00990031u,
         KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY, KILN_GF_STABILITY_ADVANCED,
         KILN_GF_MODE_CALL, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
        {"test.callExNoCall", "CallEx NoCall Fn", "test/CallExNoCall", "", 0x00990032u,
         KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY, KILN_GF_STABILITY_SERVICE,
         KILN_GF_MODE_OBSERVE, 1u, 0u, KILN_SIG_VOID, 0u, false, nullptr, 0u},
        {"test.callExClient", "CallEx Client Fn", "test/CallExClient", "", 0x00990033u,
         KILN_GF_SIDE_CLIENT, KILN_GF_THREAD_CLIENT_MAIN, KILN_GF_STABILITY_SERVICE,
         KILN_GF_MODE_CALL, 1u, 0u, KILN_SIG_VOID, 0u, false, nullptr, 0u},
    };
    struct UnwindEx {
        int code = 0;
    };

    MockHost host;
    host.side = KILN_SIDE_SERVER;
    const uintptr_t kTarget = host.image_base + 0x90000;
    const uintptr_t kCont = kTarget + 0x10000000ull;  // what MockHost::install_entry_hook assigns
    host.symbols["test/CallExSvc"] = kTarget;
    host.symbols["test/CallExAdv"] = host.image_base + 0x91000;
    host.symbols["test/CallExNoCall"] = host.image_base + 0x92000;
    host.owner_names[1] = "service:kiln-chat.dll";
    host.owner_names[2] = "plugin:kiln-emf.dll";  // trusted shipped plugin (not in advanced_mod_owners)
    host.owner_names[50] = "plugin:third-party.dll";
    host.advanced_mod_owners.insert(50);
    host.revoked_owners.insert(99);

    GameFunctionsCore core(host.make_env(true), kCallExFuncs, 4);
    const KilnGateFunctionsApi* api = core.table();
    if (!api) return;

    check(api->header.size == sizeof(KilnGateFunctionsApi) && api->call_ex != nullptr,
          "call_ex: table has full v1+call_ex size and non-null call_ex");

    // 12a) Validation
    uint64_t stack_buf[1] = {42};
    KilnCallFrame frame{};
    frame.gpr[0] = 10;
    frame.stack = stack_buf;

    check(api->call_ex(1, 0x00990030u, nullptr, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_ERR_INVALID_ARGUMENT,
          "call_ex: null frame -> INVALID_ARGUMENT");
    check(api->call_ex(1, 0x00990030u, &frame, 0, (1u << 2)) == KILN_ERR_INVALID_ARGUMENT,
          "call_ex: unknown flag bit -> INVALID_ARGUMENT");
    check(api->call_ex(1, 0x00990030u, &frame, 0, KILN_GF_CALL_EX_BYPASS_ALL | KILN_GF_CALL_EX_DOWNSTREAM) ==
              KILN_ERR_INVALID_ARGUMENT,
          "call_ex: mutually exclusive BYPASS_ALL | DOWNSTREAM -> INVALID_ARGUMENT");
    check(api->call_ex(99, 0x00990030u, &frame, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_ERR_REVOKED,
          "call_ex: revoked owner -> REVOKED");
    check(api->call_ex(1, 0xDEADBEEFu, &frame, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_ERR_NOT_FOUND,
          "call_ex: unknown stable_id -> NOT_FOUND");
    check(api->call_ex(1, 0x00990032u, &frame, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_GF_ERR_MODE_DENIED,
          "call_ex: no CALL mode -> MODE_DENIED");
    check(api->call_ex(1, 0x00990033u, &frame, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_GF_ERR_WRONG_SIDE,
          "call_ex: wrong side -> WRONG_SIDE");
    check(api->call_ex(50, 0x00990030u, &frame, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_OK &&
              host.last_call_target == kTarget,
          "call_ex: untrusted plugin/mod allowed on SERVICE function");
    check(api->call_ex(2, 0x00990030u, &frame, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_OK &&
              host.last_call_target == kTarget,
          "call_ex: trusted plugin allowed on SERVICE function; unhooked BYPASS_ALL calls target");
    check(api->call_ex(50, 0x00990031u, &frame, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_OK,
          "call_ex: untrusted plugin allowed on ADVANCED function");

    host.threads[KILN_GF_THREAD_SERVER_TICK] = false;
    check(api->call_ex(1, 0x00990030u, &frame, 0, KILN_GF_CALL_EX_DOWNSTREAM) == KILN_ERR_WRONG_THREAD,
          "call_ex: wrong thread -> WRONG_THREAD");
    host.threads[KILN_GF_THREAD_SERVER_TICK] = true;

    host.features["test.callex"] = false;
    check(api->call_ex(1, 0x00990030u, &frame, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_ERR_UNAVAILABLE,
          "call_ex: capability off -> UNAVAILABLE");
    check(api->call_ex(1, 0x00990030u, &frame, 0, KILN_GF_CALL_EX_DOWNSTREAM) == KILN_ERR_UNAVAILABLE,
          "call_ex: DOWNSTREAM capability off -> UNAVAILABLE");
    host.features["test.callex"] = true;

    KilnCallFrame no_stack{};
    check(api->call_ex(1, 0x00990030u, &no_stack, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_ERR_INVALID_ARGUMENT,
          "call_ex: missing stack when stack_args > 0 -> INVALID_ARGUMENT");
    check(api->call_ex(1, 0x00990030u, &no_stack, 0, KILN_GF_CALL_EX_DOWNSTREAM) == KILN_ERR_INVALID_ARGUMENT,
          "call_ex: DOWNSTREAM missing stack when stack_args > 0 -> INVALID_ARGUMENT");

    // 12b) flags == 0 behaves identically to call()
    host.call_with_frame_ret = 0x4242ull;
    check(api->call_ex(1, 0x00990030u, &frame, 0, 0) == KILN_OK && frame.rax == 0x4242ull &&
              host.last_call_target == kTarget,
          "call_ex: flags == 0 calls target identically to call()");

    // 12c) Subscribe full priority stack on test.callExSvc (installs physical entry hook with continuation kCont)
    std::vector<std::string> log;
    bool cancel_b_neg10 = false;
    bool saw_nonzero_caller = false;
    struct Tag {
        std::vector<std::string>* log;
        const char* name;
        const KilnGateFunctionsApi* api;
        bool* cancel_flag;
        bool* saw_nonzero_caller;
    };
    auto before_fn = [](KilnGameFuncCall* c, void* u) {
        auto* t = static_cast<Tag*>(u);
        if (c->caller != 0) *t->saw_nonzero_caller = true;
        t->log->push_back(t->name);
        c->frame->gpr[0] += 1;
        if (t->cancel_flag && *t->cancel_flag) {
            c->flags |= KILN_GF_CALL_CANCELLED;
            c->frame->rax = 0xCA9CE1ull;
        }
    };
    auto after_fn = [](KilnGameFuncCall* c, void* u) {
        auto* t = static_cast<Tag*>(u);
        if (c->caller != 0) *t->saw_nonzero_caller = true;
        t->log->push_back(t->name);
        c->frame->rax += 10;
    };
    auto obs_fn = [](KilnGameFuncCall* c, void* u) {
        auto* t = static_cast<Tag*>(u);
        if (c->caller != 0) *t->saw_nonzero_caller = true;
        t->log->push_back(t->name);
        c->frame->rax = 0xBADBADull;  // isolated copy; must not leak
    };
    auto ov_fn = [](KilnGameFuncCall* c, void* u) {
        auto* t = static_cast<Tag*>(u);
        if (c->caller != 0) *t->saw_nonzero_caller = true;
        t->log->push_back(t->name);
        (void)t->api->call_original(c);
        c->frame->rax += 1000;
    };

    Tag b_p10{&log, "B+10", api, nullptr, &saw_nonzero_caller};
    Tag b_0{&log, "B0", api, nullptr, &saw_nonzero_caller};
    Tag b_m10{&log, "B-10", api, &cancel_b_neg10, &saw_nonzero_caller};
    Tag b_m100{&log, "B-100", api, nullptr, &saw_nonzero_caller};
    Tag a_p10{&log, "A+10", api, nullptr, &saw_nonzero_caller};
    Tag a_0{&log, "A0", api, nullptr, &saw_nonzero_caller};
    Tag a_m10{&log, "A-10", api, nullptr, &saw_nonzero_caller};
    Tag a_m100{&log, "A-100", api, nullptr, &saw_nonzero_caller};
    Tag o_0{&log, "O0", api, nullptr, &saw_nonzero_caller};
    Tag o_m50{&log, "O-50", api, nullptr, &saw_nonzero_caller};
    Tag ov_m20{&log, "OV-20", api, nullptr, &saw_nonzero_caller};
    Tag ov_0{&log, "OV0", api, nullptr, &saw_nonzero_caller};

    auto sub = [&](uint32_t phase, int32_t prio, KilnGameFuncFn fn, Tag* ctx) {
        KilnGameFuncSubDesc d{};
        d.size = sizeof(d);
        d.func_id = 0x00990030u;
        d.phase = phase;
        d.priority = prio;
        KilnHandle h = 0;
        check(api->subscribe(1, &d, fn, ctx, &h) == KILN_OK && h != 0,
              std::string("call_ex: sub ") + ctx->name);
        return h;
    };

    sub(KILN_GF_PHASE_BEFORE, 10, before_fn, &b_p10);
    sub(KILN_GF_PHASE_BEFORE, 0, before_fn, &b_0);
    sub(KILN_GF_PHASE_BEFORE, -10, before_fn, &b_m10);
    sub(KILN_GF_PHASE_BEFORE, -100, before_fn, &b_m100);
    sub(KILN_GF_PHASE_AFTER, 10, after_fn, &a_p10);
    sub(KILN_GF_PHASE_AFTER, 0, after_fn, &a_0);
    sub(KILN_GF_PHASE_AFTER, -10, after_fn, &a_m10);
    sub(KILN_GF_PHASE_AFTER, -100, after_fn, &a_m100);
    sub(KILN_GF_PHASE_OBSERVE, 0, obs_fn, &o_0);
    sub(KILN_GF_PHASE_OBSERVE, -50, obs_fn, &o_m50);
    // Register OV-20 BEFORE OV0 so OV0 has higher seq, proving DOWNSTREAM(0) skips OV0 and picks OV-20!
    KilnHandle h_ov_m20 = sub(KILN_GF_PHASE_OVERRIDE, -20, ov_fn, &ov_m20);
    sub(KILN_GF_PHASE_OVERRIDE, 0, ov_fn, &ov_0);

    // 12d) BYPASS_ALL while hooked: invokes continuation kCont (NOT kTarget), skips ALL subscribers!
    log.clear();
    host.last_call_target = 0;
    host.call_with_frame_ret = 500;
    frame.gpr[0] = 10;
    frame.rax = 0;
    check(api->call_ex(1, 0x00990030u, &frame, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_OK &&
              host.last_call_target == kCont && frame.rax == 500 && log.empty(),
          "call_ex(BYPASS_ALL): invoked continuation kCont, skipped all subscribers, returned 500");

    // BYPASS_ALL fault -> KILN_GF_ERR_FAULTED
    host.call_with_frame_fault = true;
    check(api->call_ex(1, 0x00990030u, &frame, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_GF_ERR_FAULTED,
          "call_ex(BYPASS_ALL): fault -> KILN_GF_ERR_FAULTED");
    host.call_with_frame_fault = false;

    // 12e) DOWNSTREAM(below_priority=0): runs ONLY priority < 0 in BEFORE/OVERRIDE/AFTER/OBSERVE order, calls kCont!
    log.clear();
    saw_nonzero_caller = false;
    host.last_call_target = 0;
    host.call_with_frame_hook = [&](uintptr_t target, KilnCallFrame* f, uint32_t nstack) -> bool {
        log.push_back(target == kCont ? "CONT" : "TARGET");
        check(nstack == 1, "call_ex(DOWNSTREAM): nstack == 1");
        f->rax = f->gpr[0] * 10;  // 10 + 2 (B-10, B-100) = 12 -> 120
        return true;
    };
    frame.gpr[0] = 10;
    frame.rax = 0;
    check(api->call_ex(1, 0x00990030u, &frame, 0, KILN_GF_CALL_EX_DOWNSTREAM) == KILN_OK,
          "call_ex(DOWNSTREAM, 0): returns OK");
    // 120 + 1000 (OV-20) + 10 (A-100) + 10 (A-10) = 1140
    const std::vector<std::string> want_ds0 = {"B-10", "B-100", "OV-20", "CONT", "A-100", "A-10", "O-50"};
    check(log == want_ds0 && frame.rax == 1140 && !saw_nonzero_caller && host.last_call_target == kCont,
          "call_ex(DOWNSTREAM, 0): exact filtered order, continuation called, caller==0, rax==1140");

    // 12f) DOWNSTREAM(below_priority=-10): skips B-10 and A-10 as well (strict <)
    log.clear();
    frame.gpr[0] = 10;
    frame.rax = 0;
    check(api->call_ex(1, 0x00990030u, &frame, -10, KILN_GF_CALL_EX_DOWNSTREAM) == KILN_OK,
          "call_ex(DOWNSTREAM, -10): returns OK");
    const std::vector<std::string> want_ds_m10 = {"B-100", "OV-20", "CONT", "A-100", "O-50"};
    check(log == want_ds_m10 && frame.rax == 1120,
          "call_ex(DOWNSTREAM, -10): strict priority < -10 (11*10 + 1000 + 10 = 1120)");

    // 12g) DOWNSTREAM(below_priority=INT32_MIN): runs zero subscribers, invokes kCont directly
    log.clear();
    frame.gpr[0] = 7;
    frame.rax = 0;
    check(api->call_ex(1, 0x00990030u, &frame, INT32_MIN, KILN_GF_CALL_EX_DOWNSTREAM) == KILN_OK &&
              log == std::vector<std::string>{"CONT"} && frame.rax == 70,
          "call_ex(DOWNSTREAM, INT32_MIN): skips all subscribers and runs kCont directly");

    // 12h) Downstream BEFORE cancel skips remaining BEFORE, OVERRIDE, and kCont, runs filtered AFTER & OBSERVE
    log.clear();
    cancel_b_neg10 = true;
    frame.gpr[0] = 10;
    frame.rax = 0;
    check(api->call_ex(1, 0x00990030u, &frame, 0, KILN_GF_CALL_EX_DOWNSTREAM) == KILN_OK,
          "call_ex(DOWNSTREAM): cancelled returns OK");
    const std::vector<std::string> want_ds_cancel = {"B-10", "A-100", "A-10", "O-50"};
    check(log == want_ds_cancel && frame.rax == 0xCA9CE1ull + 20,
          "call_ex(DOWNSTREAM): cancel skipped B-100, OV-20, CONT and ran A-100, A-10, O-50");
    cancel_b_neg10 = false;

    // 12i) Downstream call_with_frame fault without override -> returns KILN_GF_ERR_FAULTED and runs filtered AFTER
    check(api->unsubscribe(h_ov_m20) == KILN_OK, "call_ex: unsub OV-20");
    log.clear();
    host.call_with_frame_hook = [&](uintptr_t, KilnCallFrame*, uint32_t) -> bool {
        log.push_back("CONT_FAULT");
        return false;
    };
    check(api->call_ex(1, 0x00990030u, &frame, 0, KILN_GF_CALL_EX_DOWNSTREAM) == KILN_GF_ERR_FAULTED,
          "call_ex(DOWNSTREAM): continuation fault -> KILN_GF_ERR_FAULTED");
    const std::vector<std::string> want_ds_fault = {"B-10", "B-100", "CONT_FAULT", "A-100", "A-10", "O-50"};
    check(log == want_ds_fault, "call_ex(DOWNSTREAM): continuation fault still ran filtered AFTER");
    host.call_with_frame_hook = nullptr;

    // 12j) Fake takes precedence for BOTH BYPASS_ALL and DOWNSTREAM, and unwind-safe AfterGuard runs filtered AFTER on throw!
    int fake_calls = 0;
    bool fake_throw = false;
    struct FakeCtx {
        int* calls;
        bool* should_throw;
        std::vector<std::string>* log;
    } fctx{&fake_calls, &fake_throw, &log};
    KilnHandle fh = 0;
    check(api->set_fake(0x00990030u, [](KilnCallFrame* f, void* u) -> KilnResult {
        auto* c = static_cast<FakeCtx*>(u);
        ++(*c->calls);
        if (*c->should_throw) {
            c->log->push_back("FAKE_THROW");
            throw UnwindEx{77};
        }
        c->log->push_back("FAKE");
        f->rax = 888;
        return KILN_OK;
    }, &fctx, &fh) == KILN_OK, "call_ex: set_fake");

    log.clear();
    check(api->call_ex(1, 0x00990030u, &frame, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_OK &&
              log == std::vector<std::string>{"FAKE"} && frame.rax == 888 && fake_calls == 1,
          "call_ex(BYPASS_ALL): respects fake directly and skips all subscribers");

    log.clear();
    fake_throw = true;
    int caught = 0;
    try {
        (void)api->call_ex(1, 0x00990030u, &frame, 0, KILN_GF_CALL_EX_DOWNSTREAM);
    } catch (const UnwindEx& ex) {
        caught = ex.code;
    }
    const std::vector<std::string> want_ds_unwind = {"B-10", "B-100", "FAKE_THROW", "A-100", "A-10"};
    check(caught == 77 && log == want_ds_unwind,
          "call_ex(DOWNSTREAM): exception unwind runs ONLY filtered AFTER in LIFO and skips OBSERVE");
    fake_throw = false;
    check(api->clear_fake(fh) == KILN_OK, "call_ex: clear_fake");

    // 12k) Downstream OVERRIDE whose call_original faults -> propagates KILN_GF_ERR_FAULTED (normal & faulted override)
    {
        struct OvFaultCtx {
            const KilnGateFunctionsApi* api;
            KilnResult rc1 = KILN_OK;
            KilnResult rc2 = KILN_OK;
        } ovf{api};
        KilnGameFuncSubDesc od{};
        od.size = sizeof(od);
        od.func_id = 0x00990030u;
        od.phase = KILN_GF_PHASE_OVERRIDE;
        od.priority = -25;
        KilnHandle hov = 0;
        check(api->subscribe(1, &od, [](KilnGameFuncCall* c, void* u) {
            auto* ctx = static_cast<OvFaultCtx*>(u);
            ctx->rc1 = ctx->api->call_original(c);
            ctx->rc2 = ctx->api->call_original(c);  // repeat call must preserve fault rc
        }, &ovf, &hov) == KILN_OK, "call_ex: sub faulting-orig override");

        host.call_with_frame_fault = true;
        check(api->call_ex(1, 0x00990030u, &frame, 0, KILN_GF_CALL_EX_DOWNSTREAM) == KILN_GF_ERR_FAULTED,
              "call_ex(DOWNSTREAM): downstream OVERRIDE calling faulting original propagates KILN_GF_ERR_FAULTED");
        check(ovf.rc1 == KILN_GF_ERR_FAULTED && ovf.rc2 == KILN_GF_ERR_FAULTED,
              "call_ex(DOWNSTREAM): repeat call_original preserves KILN_GF_ERR_FAULTED");
        host.call_with_frame_fault = false;
        check(api->unsubscribe(hov) == KILN_OK, "call_ex: unsub faulting-orig override");
    }

    // 12l) Fake cleared during BEFORE subscriber: pinned_fake prevents TOCTOU UNAVAILABLE
    {
        KilnHandle fh2 = 0;
        int f2_calls = 0;
        check(api->set_fake(0x00990030u, [](KilnCallFrame* f, void* u) -> KilnResult {
            ++(*static_cast<int*>(u));
            f->rax = 1234;
            return KILN_OK;
        }, &f2_calls, &fh2) == KILN_OK, "call_ex: set_fake for pinned_fake test");

        struct ClearCtx {
            const KilnGateFunctionsApi* api;
            KilnHandle fh;
        } cctx{api, fh2};
        KilnGameFuncSubDesc bd{};
        bd.size = sizeof(bd);
        bd.func_id = 0x00990030u;
        bd.phase = KILN_GF_PHASE_BEFORE;
        bd.priority = -5;
        KilnHandle hb = 0;
        check(api->subscribe(1, &bd, [](KilnGameFuncCall*, void* u) {
            auto* cc = static_cast<ClearCtx*>(u);
            (void)cc->api->clear_fake(cc->fh);
        }, &cctx, &hb) == KILN_OK, "call_ex: sub BEFORE that clears fake");

        frame.rax = 0;
        // fake sets 1234, then filtered AFTER A-100 (+10) and A-10 (+10) -> 1254
        check(api->call_ex(1, 0x00990030u, &frame, 0, KILN_GF_CALL_EX_DOWNSTREAM) == KILN_OK &&
                  f2_calls == 1 && frame.rax == 1254,
              "call_ex(DOWNSTREAM): pinned fake survives concurrent/BEFORE clear_fake");
        check(api->unsubscribe(hb) == KILN_OK, "call_ex: unsub BEFORE fake clearer");
    }

    // 12m) Unhooked function (entry_hook == 0) with call_ex(DOWNSTREAM) calls target directly
    {
        const uintptr_t kAdvTarget = host.image_base + 0x91000;
        host.last_call_target = 0;
        host.call_with_frame_ret = 0x5555ull;
        KilnCallFrame af{};
        check(api->call_ex(1, 0x00990031u, &af, 0, KILN_GF_CALL_EX_DOWNSTREAM) == KILN_OK &&
                  host.last_call_target == kAdvTarget && af.rax == 0x5555ull,
              "call_ex(DOWNSTREAM): unhooked function (entry_hook==0) invokes target directly");
    }

    // 12n) Recursive call_ex(DOWNSTREAM) from inside a live OVERRIDE(0) with downstream OVERRIDE(-20) calling call_original
    {
        int outer_orig_before = host.orig_frame_calls;
        int inner_direct_hits = 0;
        host.call_with_frame_hook = [&](uintptr_t target, KilnCallFrame* f, uint32_t) -> bool {
            if (target == kCont) ++inner_direct_hits;
            f->rax = f->gpr[0] + 50;
            return true;
        };

        struct InnerOv {
            const KilnGateFunctionsApi* api;
            int hits = 0;
        } inner_ov{api};
        KilnGameFuncSubDesc iod{};
        iod.size = sizeof(iod);
        iod.func_id = 0x00990030u;
        iod.phase = KILN_GF_PHASE_OVERRIDE;
        iod.priority = -20;
        KilnHandle h_inner_ov = 0;
        check(api->subscribe(1, &iod, [](KilnGameFuncCall* c, void* u) {
            auto* io = static_cast<InnerOv*>(u);
            ++io->hits;
            (void)io->api->call_original(c);
            c->frame->rax += 100;
        }, &inner_ov, &h_inner_ov) == KILN_OK, "call_ex: sub inner override -20");

        struct OuterOv {
            const KilnGateFunctionsApi* api;
            uint64_t* stack_buf;
            KilnResult inner_rc = KILN_ERR_INTERNAL;
            uint64_t inner_rax = 0;
            KilnResult outer_orig_rc = KILN_ERR_INTERNAL;
        } outer_ov{api, stack_buf};
        KilnGameFuncSubDesc ood{};
        ood.size = sizeof(ood);
        ood.func_id = 0x00990030u;
        ood.phase = KILN_GF_PHASE_OVERRIDE;
        ood.priority = 0;
        KilnHandle h_outer_ov = 0;
        check(api->subscribe(1, &ood, [](KilnGameFuncCall* c, void* u) {
            auto* oo = static_cast<OuterOv*>(u);
            KilnCallFrame inner_f{};
            inner_f.gpr[0] = 7;
            inner_f.stack = oo->stack_buf;
            oo->inner_rc = oo->api->call_ex(1, 0x00990030u, &inner_f, 0, KILN_GF_CALL_EX_DOWNSTREAM);
            oo->inner_rax = inner_f.rax;
            oo->outer_orig_rc = oo->api->call_original(c);
            c->frame->rax = 9000 + oo->inner_rax;
        }, &outer_ov, &h_outer_ov) == KILN_OK, "call_ex: sub outer override 0");

        // Trigger via live entry trampoline (OrigMode::LiveHook)
        auto [tramp, tuser] = host.installed_entry_trampolines[0];
        KilnCallFrame lf{};
        lf.gpr[0] = 1;
        lf.stack = stack_buf;
        (void)tramp(&lf, tuser);

        // inner_f: 7 + 2 (B-10, B-100) + 50 (kCont) + 100 (inner_ov) + 20 (A-100, A-10) = 179
        // outer_f: 9000 + 179 = 9179, then outer AFTER (+10 * 4 = +40) = 9219
        check(outer_ov.inner_rc == KILN_OK && outer_ov.outer_orig_rc == KILN_OK &&
                  inner_ov.hits == 1 && inner_direct_hits == 1 &&
                  host.orig_frame_calls == outer_orig_before + 1 &&
                  outer_ov.inner_rax == 179 && lf.rax == 9219,
              "call_ex(DOWNSTREAM): recursive call inside live OVERRIDE nests OrigContext cleanly (DirectTarget vs LiveHook)");

        host.call_with_frame_hook = nullptr;
        check(api->unsubscribe(h_outer_ov) == KILN_OK, "call_ex: unsub outer override");
        check(api->unsubscribe(h_inner_ov) == KILN_OK, "call_ex: unsub inner override");
    }
}

// ---- Test 13: Generated ModifyEvent::flush_() dirty-bit writeback preserves upper 32 bits of untouched 32-bit regs --
void test_modify_event_dirty_bit_writeback() {
    namespace gf = kiln::gate::functions;
    MockHost host;
    host.side = KILN_SIDE_CLIENT;
    host.symbols["ui/GemForgeActions"] = host.image_base + 0xA0000;
    host.symbols["ui/GemForgeAffordSlot"] = host.image_base + 0xA0100;

    GameFunctionsCore core(host.make_env(false));
    gf::bind(core.table());

    // Dual-shape 32-bit tap: haveCount (eax) and haveCountLegacy (esi) are BOTH uint32_t writes!
    // Modifying ONLY haveCount must preserve all 64 bits of rsi (including upper 32 bits).
    {
        auto sub = gf::ui::gemForgeActions::tap_affordSlot::modify(
            1, [](gf::ui::gemForgeActions::tap_affordSlot::ModifyEvent& ev) {
                check(ev.haveCount == 5u && ev.haveCountLegacy == 10u,
                      "dirty-bit: decoded both 32-bit fields from 64-bit regs");
                ev.haveCount = 42u;
                // Deliberately leave ev.haveCountLegacy untouched!
            });
        check(sub.ok(), "dirty-bit: subscribe tap_affordSlot modify");

        KilnRegisters regs{};
        regs.rax = 0x1122334400000005ull;
        regs.rsi = 0x556677880000000Aull;
        check(gf::ui::gemForgeActions::tap_affordSlot::trigger_for_test(regs, 0) == KILN_OK,
              "dirty-bit: trigger_for_test OK");
        check(regs.rax == 42ull, "dirty-bit: modified 32-bit haveCount written to rax");
        check(regs.rsi == 0x556677880000000Aull,
              "dirty-bit: unmodified 32-bit haveCountLegacy preserved all 64 bits of rsi (upper 32 bits intact!)");
    }

    // Leaving BOTH fields untouched preserves all 64 bits of both rax and rsi!
    {
        auto sub = gf::ui::gemForgeActions::tap_affordSlot::modify(
            1, [](gf::ui::gemForgeActions::tap_affordSlot::ModifyEvent& ev) {
                (void)ev.haveCount;
                (void)ev.haveCountLegacy;
            });
        KilnRegisters regs{};
        regs.rax = 0xDEADBEEF00000007ull;
        regs.rsi = 0xCAFEBABE00000009ull;
        check(gf::ui::gemForgeActions::tap_affordSlot::trigger_for_test(regs, 0) == KILN_OK,
              "dirty-bit: noop trigger_for_test OK");
        check(regs.rax == 0xDEADBEEF00000007ull && regs.rsi == 0xCAFEBABE00000009ull,
              "dirty-bit: untouched modify callback preserved all 64 bits of rax and rsi");
    }

    gf::bind(nullptr);
}

// ---- Test 15: a fault switches off every subscription its owner holds on that function (pairs go together) ---------
void test_fault_disables_owner_pairs() {
    static const TapDesc kPairTaps[] = {
        {"pairTap", "pair/Tap", "", KILN_GF_TAP_MODIFY, false, KILN_GF_REG_RAX, KILN_GF_REG_RAX},
    };
    static const FuncDesc kPairFuncs[] = {
        {"test.pairFn", "Pair Fn", "pair/Fn", "", 0x00990050u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER, 1u, 0u,
         KILN_SIG_U64, 8u, false, kPairTaps, 1u},
        {"test.otherFn", "Other Fn", "pair/Other", "", 0x00990051u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_BEFORE, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
    };
    MockHost host;
    host.symbols["pair/Fn"] = host.image_base + 0xC0000;
    host.symbols["pair/Tap"] = host.image_base + 0xC0040;
    host.symbols["pair/Other"] = host.image_base + 0xC1000;
    host.owner_names[5] = "mod:noclip";
    host.owner_names[6] = "mod:other";
    GameFunctionsCore core(host.make_env(true), kPairFuncs, 2);
    const KilnGateFunctionsApi* api = core.table();

    struct Pair {
        int before_runs = 0;
        int after_runs = 0;
        int tap_runs = 0;
        int other_runs = 0;
        bool collision_off = false;
    } p5, p6;
    int after_fault_tag = 0;
    auto sub = [&](KilnOwner owner, uint32_t func_id, uint32_t phase, KilnGameFuncFn fn, void* user, const char* lbl) {
        KilnGameFuncSubDesc d{};
        d.size = sizeof(d);
        d.func_id = func_id;
        d.phase = phase;
        d.label = KilnStr{lbl, std::strlen(lbl)};
        KilnHandle h = 0;
        check(api->subscribe(owner, &d, fn, user, &h) == KILN_OK, std::string("pairs: subscribe ") + lbl);
        return h;
    };
    // Owner 5: BEFORE turns collision off, AFTER turns it back on (faults), a tap, and a BEFORE on another function.
    sub(5, 0x00990050u, KILN_GF_PHASE_BEFORE, [](KilnGameFuncCall*, void* u) {
        auto* p = static_cast<Pair*>(u);
        ++p->before_runs;
        p->collision_off = true;
    }, &p5, "noclip-before");
    const KilnHandle h_after = sub(5, 0x00990050u, KILN_GF_PHASE_AFTER, [](KilnGameFuncCall*, void*) {
    }, &after_fault_tag, "noclip-after");
    KilnGameFuncTapDesc td{};
    td.size = sizeof(td);
    td.func_id = 0x00990050u;
    td.tap_index = 0;
    td.mode = KILN_GF_TAP_OBSERVE;
    KilnHandle h_tap = 0;
    check(api->subscribe_tap(5, &td, [](KilnRegisters*, uintptr_t, void* u) { ++static_cast<Pair*>(u)->tap_runs; },
                             &p5, &h_tap) == KILN_OK, "pairs: subscribe owner-5 tap");
    sub(5, 0x00990051u, KILN_GF_PHASE_BEFORE, [](KilnGameFuncCall*, void* u) { ++static_cast<Pair*>(u)->other_runs; },
        &p5, "noclip-other-fn");
    // Owner 6: an AFTER on the same function, untouched by owner 5's fault.
    sub(6, 0x00990050u, KILN_GF_PHASE_AFTER, [](KilnGameFuncCall*, void* u) { ++static_cast<Pair*>(u)->after_runs; },
        &p6, "other-after");
    {
        std::lock_guard l(host.mu);
        host.fault_sub_users.insert(&after_fault_tag);
    }
    const int notify_before = host.notify_count.load();
    KilnCallFrame f{};
    check(api->invoke_hook_for_test(0x00990050u, &f, 0) == KILN_OK, "pairs: invoke with faulting AFTER");
    check(p5.before_runs == 1 && p6.after_runs == 1, "pairs: owner-5 BEFORE and owner-6 AFTER ran in the faulting call");
    KilnGameFuncInfo fi{};
    fi.size = sizeof(fi);
    KilnGameFuncTapInfo ti{};
    ti.size = sizeof(ti);
    check(api->info(0x00990050u, &fi) == KILN_OK && fi.subscriber_count == 1,
          "pairs: faulting AFTER took its owner's BEFORE with it (only owner 6's AFTER left)");
    check(api->tap_info(0x00990050u, 0, &ti) == KILN_OK && ti.subscriber_count == 0,
          "pairs: and its owner's tap on the same function");
    check(api->info(0x00990051u, &fi) == KILN_OK && fi.subscriber_count == 1,
          "pairs: its owner's subscription on another function stays");
    check(host.notify_count.load() > notify_before, "pairs: notify_changed after the fault");
    {
        std::lock_guard l(host.mu);
        check(host.fault_reports.size() == 1 && host.fault_reports[0].func_id == "test.pairFn" &&
                  host.fault_reports[0].where == "after" && host.fault_reports[0].owner == 5 &&
                  host.fault_reports[0].owner_name == "mod:noclip" && host.fault_reports[0].label == "noclip-after" &&
                  host.fault_reports[0].handle == h_after && host.fault_reports[0].also_disabled == 2,
              "pairs: one fault report naming function, stage, owner, label, handle and the 2 others switched off");
        host.fault_sub_users.clear();
        host.fault_reports.clear();
    }
    KilnCallFrame f2{};
    check(api->invoke_hook_for_test(0x00990050u, &f2, 0) == KILN_OK && p5.before_runs == 1 && p6.after_runs == 2,
          "pairs: next call runs owner 6's AFTER only (the BEFORE no longer turns collision off)");
    KilnRegisters regs{};
    check(api->trigger_tap_for_test(0x00990050u, 0, &regs, 0) == KILN_OK && p5.tap_runs == 0,
          "pairs: owner 5's tap no longer runs");
    check(api->unsubscribe(h_after) == KILN_ERR_NOT_FOUND && api->unsubscribe(h_tap) == KILN_ERR_NOT_FOUND,
          "pairs: removed handles are gone");

    // A faulting BEFORE: its owner's AFTER is skipped by the same call already.
    int before_fault_tag = 0;
    Pair p7;
    sub(7, 0x00990050u, KILN_GF_PHASE_BEFORE, [](KilnGameFuncCall*, void*) {}, &before_fault_tag, "b7");
    sub(7, 0x00990050u, KILN_GF_PHASE_AFTER, [](KilnGameFuncCall*, void* u) { ++static_cast<Pair*>(u)->after_runs; },
        &p7, "a7");
    {
        std::lock_guard l(host.mu);
        host.fault_sub_users.insert(&before_fault_tag);
    }
    KilnCallFrame f3{};
    check(api->invoke_hook_for_test(0x00990050u, &f3, 0) == KILN_OK && p7.after_runs == 0 && p6.after_runs == 3,
          "pairs: faulting BEFORE switched its owner's AFTER off for the same call; others still ran");
    {
        std::lock_guard l(host.mu);
        check(host.fault_reports.size() == 1 && host.fault_reports[0].where == "before" &&
                  host.fault_reports[0].also_disabled == 1,
              "pairs: BEFORE fault reported with its 1 partner");
        host.fault_sub_users.clear();
        host.fault_reports.clear();
    }

    // Owner 0 (Kiln-internal callers share it): only the faulting subscription goes.
    int zero_fault_tag = 0;
    Pair p0;
    sub(0, 0x00990050u, KILN_GF_PHASE_BEFORE, [](KilnGameFuncCall*, void*) {}, &zero_fault_tag, "z-bad");
    const KilnHandle h_zgood =
        sub(0, 0x00990050u, KILN_GF_PHASE_AFTER, [](KilnGameFuncCall*, void* u) { ++static_cast<Pair*>(u)->after_runs; },
            &p0, "z-good");
    {
        std::lock_guard l(host.mu);
        host.fault_sub_users.insert(&zero_fault_tag);
    }
    KilnCallFrame f4{};
    check(api->invoke_hook_for_test(0x00990050u, &f4, 0) == KILN_OK && p0.after_runs == 1,
          "pairs: owner 0: a faulting BEFORE leaves the other owner-0 AFTER running");
    {
        std::lock_guard l(host.mu);
        check(host.fault_reports.size() == 1 && host.fault_reports[0].also_disabled == 0,
              "pairs: owner 0 fault removes only the faulting subscription");
        host.fault_sub_users.clear();
    }

    // The installed trampolines: with nobody subscribed (the hooks stay installed) they return at once.
    auto [tramp, tramp_user] = host.installed_entry_trampolines[0];
    auto [ttramp, ttramp_user] = host.installed_tap_trampolines[{0, 0}];
    check(tramp && ttramp, "zero-subs: entry and tap trampolines installed");
    const int orig_before = host.orig_frame_calls;
    KilnCallFrame tf{};
    check(tramp(&tf, tramp_user) == KILN_TYPED_SKIP && host.orig_frame_calls == orig_before + 1,
          "zero-subs: with subscribers the trampoline dispatches (ran the original itself, SKIP)");
    check(api->revoke_owner(6) == 1 && api->unsubscribe(h_zgood) == KILN_OK, "zero-subs: last subscribers removed");
    check(tramp(&tf, tramp_user) == KILN_TYPED_CONTINUE && host.orig_frame_calls == orig_before + 1,
          "zero-subs: no subscriber left: CONTINUE, no dispatch, the chain runs the original");
    KilnRegisters tr{};
    tr.rax = 9;
    ttramp(&tr, ttramp_user);
    check(tr.rax == 9, "zero-subs: tap trampoline with no subscriber returns at once");
    KilnHandle fh = 0;
    check(api->set_fake(0x00990050u, [](KilnCallFrame* f2, void*) -> KilnResult {
        f2->rax = 0xFA;
        return KILN_OK;
    }, nullptr, &fh) == KILN_OK, "zero-subs: set_fake");
    KilnCallFrame tf2{};
    check(tramp(&tf2, tramp_user) == KILN_TYPED_SKIP && tf2.rax == 0xFA,
          "zero-subs: an active fake still dispatches with no subscriber");
    check(api->clear_fake(fh) == KILN_OK, "zero-subs: clear_fake");
}

// ---- Test 14: unsubscribe / revoke_owner / subscribe while a dispatch is in flight on another thread ----------------
// A subscriber that is mid-call when its owner is revoked keeps its user data until that call returned (destroy_user
// runs once, right after, without another registry change); later phases of the same call skip it; a plan published
// during the call is used from the next call on. Entry hooks and taps alike.
void test_unsubscribe_while_in_flight() {
    static const TapDesc kFlightTaps[] = {
        {"flightTap", "flight/Tap", "", KILN_GF_TAP_MODIFY, false, KILN_GF_REG_RAX, KILN_GF_REG_RAX},
    };
    static const FuncDesc kFlightFuncs[] = {
        {"test.inFlight", "In Flight Fn", "flight/Fn", "", 0x00990040u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER,
         1u, 0u, KILN_SIG_U64, 8u, false, kFlightTaps, 1u},
    };
    MockHost host;
    host.symbols["flight/Fn"] = host.image_base + 0xB0000;
    host.symbols["flight/Tap"] = host.image_base + 0xB0040;
    GameFunctionsCore core(host.make_env(true), kFlightFuncs, 1);
    const KilnGateFunctionsApi* api = core.table();

    struct Gate {
        std::atomic<bool> entered{false};
        std::atomic<bool> release{false};
        std::atomic<int> destroyed{0};
        std::atomic<int> after_runs{0};
        std::atomic<int> late_runs{0};
        std::atomic<uint64_t> magic{0xA11CE5ull};
    };
    auto wait_for = [](const std::atomic<bool>& flag) {
        for (int i = 0; i < 20000 && !flag.load(std::memory_order_acquire); ++i)
            std::this_thread::sleep_for(std::chrono::microseconds(100));
        return flag.load(std::memory_order_acquire);
    };
    auto dtor = [](void* u) {
        auto* g = static_cast<Gate*>(u);
        g->magic.store(0xDEADull, std::memory_order_release);
        g->destroyed.fetch_add(1, std::memory_order_acq_rel);
    };

    // Entry hook: BEFORE blocks mid-call; its owner is revoked from another thread.
    {
        Gate g;
        KilnGameFuncSubDesc d{};
        d.size = sizeof(d);
        d.func_id = 0x00990040u;
        d.phase = KILN_GF_PHASE_BEFORE;
        d.destroy_user = dtor;
        KilnHandle hb = 0;
        check(api->subscribe(5, &d, [](KilnGameFuncCall*, void* u) {
            auto* gg = static_cast<Gate*>(u);
            gg->entered.store(true, std::memory_order_release);
            for (int i = 0; i < 20000 && !gg->release.load(std::memory_order_acquire); ++i)
                std::this_thread::sleep_for(std::chrono::microseconds(100));
            if (gg->magic.load(std::memory_order_acquire) != 0xA11CE5ull) std::abort();  // user data freed under us
        }, &g, &hb) == KILN_OK, "in-flight: subscribe blocking BEFORE");
        d.phase = KILN_GF_PHASE_AFTER;
        d.destroy_user = nullptr;
        KilnHandle ha = 0;
        check(api->subscribe(5, &d, [](KilnGameFuncCall*, void* u) {
            static_cast<Gate*>(u)->after_runs.fetch_add(1, std::memory_order_acq_rel);
        }, &g, &ha) == KILN_OK, "in-flight: subscribe AFTER of the same owner");

        std::thread caller([&] {
            KilnCallFrame f{};
            api->invoke_hook_for_test(0x00990040u, &f, 0);
        });
        check(wait_for(g.entered), "in-flight: BEFORE entered on the calling thread");
        check(api->revoke_owner(5) == 2, "in-flight: revoke_owner removed both subscriptions mid-call");
        // A subscription published while the call is in flight is not run by that call.
        d.phase = KILN_GF_PHASE_AFTER;
        KilnHandle hl = 0;
        check(api->subscribe(6, &d, [](KilnGameFuncCall*, void* u) {
            static_cast<Gate*>(u)->late_runs.fetch_add(1, std::memory_order_acq_rel);
        }, &g, &hl) == KILN_OK, "in-flight: subscribe a new AFTER mid-call");
        check(g.destroyed.load() == 0, "in-flight: destroy_user deferred while the subscriber is still running");
        g.release.store(true, std::memory_order_release);
        caller.join();
        check(g.destroyed.load() == 1, "in-flight: destroy_user ran exactly once as soon as the call returned");
        check(g.after_runs.load() == 0, "in-flight: revoked AFTER skipped by the call it was revoked in");
        check(g.late_runs.load() == 0, "in-flight: AFTER subscribed mid-call not run by that call");
        KilnCallFrame f2{};
        check(api->invoke_hook_for_test(0x00990040u, &f2, 0) == KILN_OK && g.late_runs.load() == 1,
              "in-flight: AFTER subscribed mid-call runs from the next call on");
        check(api->unsubscribe(hl) == KILN_OK, "in-flight: unsubscribe late AFTER");
        check(g.destroyed.load() == 1, "in-flight: destroy_user still exactly once");
    }

    // Tap: a MODIFY subscriber blocks mid-callback; unsubscribe from another thread.
    {
        Gate g;
        KilnGameFuncTapDesc td{};
        td.size = sizeof(td);
        td.func_id = 0x00990040u;
        td.tap_index = 0;
        td.mode = KILN_GF_TAP_MODIFY;
        td.destroy_user = dtor;
        KilnHandle ht = 0;
        check(api->subscribe_tap(7, &td, [](KilnRegisters* r, uintptr_t, void* u) {
            auto* gg = static_cast<Gate*>(u);
            gg->entered.store(true, std::memory_order_release);
            for (int i = 0; i < 20000 && !gg->release.load(std::memory_order_acquire); ++i)
                std::this_thread::sleep_for(std::chrono::microseconds(100));
            if (gg->magic.load(std::memory_order_acquire) != 0xA11CE5ull) std::abort();
            r->rax = 77;
        }, &g, &ht) == KILN_OK, "in-flight tap: subscribe blocking MODIFY");
        KilnRegisters regs{};
        std::thread caller([&] { api->trigger_tap_for_test(0x00990040u, 0, &regs, 0); });
        check(wait_for(g.entered), "in-flight tap: callback entered");
        check(api->unsubscribe(ht) == KILN_OK, "in-flight tap: unsubscribe mid-callback");
        check(g.destroyed.load() == 0, "in-flight tap: destroy_user deferred while the callback runs");
        g.release.store(true, std::memory_order_release);
        caller.join();
        check(g.destroyed.load() == 1 && regs.rax == 77,
              "in-flight tap: callback finished its write, then destroy_user ran exactly once");
    }
}

// ---- Test 16: which AFTERs a cancelled call runs (reached rule), DOWNSTREAM, and KILN_GF_CALL_UNWINDING ---------------
void test_cancel_reach_and_unwinding() {
    static const FuncDesc kReachFuncs[] = {
        {"test.reach", "Reach Fn", "reach/Fn", "", 0x00990060u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_ADVANCED,
         KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER | KILN_GF_MODE_CANCEL,
         1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
    };
    struct UnwindEx {
        int code = 0;
    };
    MockHost host;
    host.symbols["reach/Fn"] = host.image_base + 0xD8000;
    GameFunctionsCore core(host.make_env(true), kReachFuncs, 1);
    const KilnGateFunctionsApi* api = core.table();
    if (!api) return;

    std::vector<std::string> log;
    bool cancel = false;
    struct Tag {
        std::vector<std::string>* log;
        const char* tag;
        bool* cancel;
    };
    // Logs the tag, plus "c" when the call is cancelled and "u" when it is unwinding.
    auto log_cb = [](KilnGameFuncCall* c, void* u) {
        auto* t = static_cast<Tag*>(u);
        std::string e = t->tag;
        if (c->flags & KILN_GF_CALL_CANCELLED) e += "c";
        if (c->flags & KILN_GF_CALL_UNWINDING) e += "u";
        t->log->push_back(e);
        if (t->cancel && *t->cancel) c->flags |= KILN_GF_CALL_CANCELLED;
    };
    std::vector<std::unique_ptr<Tag>> tags;
    auto sub = [&](KilnOwner owner, uint32_t phase, int32_t prio, const char* tag, bool canceller = false) {
        tags.push_back(std::make_unique<Tag>(Tag{&log, tag, canceller ? &cancel : nullptr}));
        KilnGameFuncSubDesc d{};
        d.size = sizeof(d);
        d.func_id = 0x00990060u;
        d.phase = phase;
        d.priority = prio;
        KilnHandle h = 0;
        check(api->subscribe(owner, &d, log_cb, tags.back().get(), &h) == KILN_OK, std::string("reach: sub ") + tag);
    };
    // Subscription order is the seq order. BEFORE chain: B5(300) B11(150) B6(100) B12(100) B0(50) B7(50).
    sub(5, KILN_GF_PHASE_BEFORE, 300, "B5");
    sub(5, KILN_GF_PHASE_AFTER, 300, "A5");          // pair above the cancel: runs
    sub(0, KILN_GF_PHASE_AFTER, 250, "A0hi");        // owner 0 is positional: above, runs
    sub(8, KILN_GF_PHASE_AFTER, 200, "A8");          // AFTER-only owner, above: runs
    sub(11, KILN_GF_PHASE_BEFORE, 150, "B11");
    sub(11, KILN_GF_PHASE_AFTER, 10, "A11");         // its BEFORE ran: runs though it sits below the cancel
    sub(9, KILN_GF_PHASE_AFTER, 100, "A9");          // AFTER-only, same priority, subscribed before the canceller: runs
    sub(6, KILN_GF_PHASE_AFTER, 100, "A6");          // the canceller's own AFTER (subscribed first): runs
    sub(6, KILN_GF_PHASE_BEFORE, 100, "B6", true);   // cancels when `cancel`
    sub(10, KILN_GF_PHASE_AFTER, 100, "A10");        // AFTER-only, same priority, subscribed after: skipped
    sub(12, KILN_GF_PHASE_BEFORE, 100, "B12");
    sub(12, KILN_GF_PHASE_AFTER, 400, "A12");        // its BEFORE never ran: skipped though it sits above
    sub(0, KILN_GF_PHASE_BEFORE, 50, "B0");
    sub(0, KILN_GF_PHASE_AFTER, 20, "A0lo");         // owner 0 is positional: below, skipped
    sub(7, KILN_GF_PHASE_BEFORE, 50, "B7");
    sub(7, KILN_GF_PHASE_AFTER, 50, "A7");           // its BEFORE never ran: skipped
    sub(13, KILN_GF_PHASE_OBSERVE, 0, "O13");

    struct Orig {
        std::vector<std::string>* log;
        bool do_throw = false;
    } orig{&log};
    KilnHandle fh = 0;
    check(api->set_fake(0x00990060u, [](KilnCallFrame* f, void* u) -> KilnResult {
        auto* o = static_cast<Orig*>(u);
        o->log->push_back(o->do_throw ? "ORIG_THROW" : "ORIG");
        if (o->do_throw) throw UnwindEx{7};
        f->rax = 1;
        return KILN_OK;
    }, &orig, &fh) == KILN_OK, "reach: set_fake");

    // 16a) Not cancelled: every stage, nothing flagged.
    KilnCallFrame frame{};
    check(api->invoke_hook_for_test(0x00990060u, &frame, 0) == KILN_OK, "reach: plain call");
    const std::vector<std::string> want_plain = {"B5", "B11", "B6", "B12", "B0", "B7", "ORIG", "A11", "A0lo", "A7",
                                                 "A10", "A6", "A9", "A8", "A0hi", "A5", "A12", "O13"};
    check(log == want_plain, "reach: uncancelled call runs every AFTER, LIFO, no CANCELLED/UNWINDING flag");

    // 16b) Cancelled by B6: only the reached AFTERs run, in the same LIFO order, flagged CANCELLED.
    log.clear();
    cancel = true;
    check(api->invoke_hook_for_test(0x00990060u, &frame, 0) == KILN_OK, "reach: cancelled call");
    const std::vector<std::string> want_cancel = {"B5", "B11", "B6", "A11c", "A6c", "A9c", "A8c", "A0hic", "A5c",
                                                  "O13c"};
    check(log == want_cancel, "reach: cancelled call runs only the AFTERs it reached (owner pairs whole, others "
                              "by chain position), flagged CANCELLED; OBSERVE still runs");

    // 16c) DOWNSTREAM below 200: the same rule over the subscribers below 200 (owner 5's BEFORE is not in this call).
    log.clear();
    check(api->call_ex(1, 0x00990060u, &frame, 200, KILN_GF_CALL_EX_DOWNSTREAM) == KILN_OK, "reach: DOWNSTREAM call");
    std::vector<std::string> afters;
    for (const auto& e : log)
        if (e[0] == 'A') afters.push_back(e);
    const std::vector<std::string> want_ds = {"A11c", "A6c", "A9c"};
    check(afters == want_ds, "reach: DOWNSTREAM cancel applies the reached rule below its priority");

    // 16d) The original throws: every AFTER runs with UNWINDING (and not CANCELLED), OBSERVE does not.
    log.clear();
    cancel = false;
    orig.do_throw = true;
    int caught = 0;
    try {
        (void)api->invoke_hook_for_test(0x00990060u, &frame, 0);
    } catch (const UnwindEx& ex) {
        caught = ex.code;
    }
    const std::vector<std::string> want_unwind = {"B5", "B11", "B6", "B12", "B0", "B7", "ORIG_THROW", "A11u",
                                                  "A0lou", "A7u", "A10u", "A6u", "A9u", "A8u", "A0hiu", "A5u", "A12u"};
    check(caught == 7 && log == want_unwind, "reach: unwinding call runs every AFTER flagged UNWINDING, no OBSERVE");

    // 16e) The next call is clean again (the flag belongs to the unwound call only).
    log.clear();
    orig.do_throw = false;
    check(api->invoke_hook_for_test(0x00990060u, &frame, 0) == KILN_OK && log == want_plain,
          "reach: UNWINDING does not leak into the next call");
}

// ---- Test 17: on_disabled (grouped fault switch-off), never on unsubscribe/revoke, 48-byte descriptors -------------
// ---- Z item 5: each subscription's handler time goes to its own account, not to the owner-0 link -------------------
namespace timing_case {
struct Account {
    KilnHandle link = 0;
    std::string owner, label;
    int timed = 0;  // timed_invoke_* calls that carried this account
};
std::mutex mu;
std::vector<std::unique_ptr<Account>> accounts;
int untimed = 0;  // guarded_invoke_* calls (no account)
}  // namespace timing_case

void test_subscriber_timing_accounts() {
    using namespace timing_case;
    static const TapDesc kTimTaps[] = {
        {"timTap", "tim/Tap", "", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RAX, 0ull},
    };
    static const FuncDesc kTimFuncs[] = {
        {"test.timFn", "Tim Fn", "tim/Fn", "", 0x00990080u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER, 1u, 0u,
         KILN_SIG_U64, 8u, false, kTimTaps, 1u},
    };
    MockHost host;
    host.symbols["tim/Fn"] = host.image_base + 0xE8000;
    host.symbols["tim/Tap"] = host.image_base + 0xE8040;
    host.owner_names[5] = "kiln.five";
    host.owner_names[6] = "some.mod";
    GameFunctionsEnv env = host.make_env(true);
    env.subscriber_account = [](void*, KilnHandle link, std::string_view owner, std::string_view label) -> void* {
        std::lock_guard l(mu);
        for (auto& a : accounts)
            if (a->link == link && a->owner == owner) return a.get();
        accounts.push_back(std::make_unique<Account>(Account{link, std::string(owner), std::string(label)}));
        return accounts.back().get();
    };
    env.timed_invoke_sub = [](void*, void* account, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user,
                              volatile const bool*) -> bool {
        ++static_cast<Account*>(account)->timed;
        fn(call, user);
        return true;
    };
    env.timed_invoke_tap = [](void*, void* account, KilnGameTapFn fn, KilnRegisters* regs, uintptr_t caller,
                              void* user) -> bool {
        ++static_cast<Account*>(account)->timed;
        fn(regs, caller, user);
        return true;
    };
    env.guarded_invoke_sub = [](void*, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user, volatile const bool*) {
        ++untimed;
        fn(call, user);
        return true;
    };
    GameFunctionsCore core(env, kTimFuncs, 1);
    const KilnGateFunctionsApi* api = core.table();
    if (!api) return;
    int runs = 0;
    auto sub = [&](KilnOwner owner, uint32_t phase) {
        KilnGameFuncSubDesc d{};
        d.size = sizeof(d);
        d.func_id = 0x00990080u;
        d.phase = phase;
        KilnHandle h = 0;
        check(api->subscribe(owner, &d, [](KilnGameFuncCall*, void* u) { ++*static_cast<int*>(u); }, &runs, &h) ==
                  KILN_OK,
              "timing: subscribe");
    };
    sub(5, KILN_GF_PHASE_BEFORE);
    sub(5, KILN_GF_PHASE_AFTER);
    sub(6, KILN_GF_PHASE_BEFORE);
    KilnGameFuncTapDesc td{};
    td.size = sizeof(td);
    td.func_id = 0x00990080u;
    td.tap_index = 0;
    td.mode = KILN_GF_TAP_OBSERVE;
    KilnHandle ht = 0;
    check(api->subscribe_tap(5, &td, [](KilnRegisters*, uintptr_t, void* u) { ++*static_cast<int*>(u); }, &runs, &ht) ==
              KILN_OK,
          "timing: subscribe tap");
    KilnCallFrame f{};
    check(api->invoke_hook_for_test(0x00990080u, &f, 0) == KILN_OK, "timing: invoke");
    KilnRegisters regs{};
    check(api->trigger_tap_for_test(0x00990080u, 0, &regs, 0) == KILN_OK, "timing: tap");
    check(runs == 4, "timing: every subscriber ran");
    std::lock_guard l(mu);
    check(accounts.size() == 3, "timing: one account per (physical link, owner): kiln.five's entry pair shares one");
    const Account* five = nullptr;
    const Account* mod = nullptr;
    const Account* tap = nullptr;
    for (auto& a : accounts) {
        if (a->owner == "kiln.five" && a->label == "test.timFn") five = a.get();
        if (a->owner == "some.mod") mod = a.get();
        if (a->owner == "kiln.five" && a->label == "test.timFn#timTap") tap = a.get();
    }
    check(five && mod && tap, "timing: accounts named by owner and function (tap: function#tap)");
    check(five && five->timed == 2 && mod && mod->timed == 1 && tap && tap->timed == 1,
          "timing: each subscriber call is timed on its own owner's account");
    check(five && tap && five->link != 0 && tap->link != 0 && five->link != tap->link,
          "timing: accounts sit on the entry link and the tap link");
    check(untimed == 0, "timing: no subscriber call went untimed");
}

void test_on_disabled() {
    static const TapDesc kDisTaps[] = {
        {"disTap", "dis/Tap", "", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RAX, 0ull},
    };
    static const FuncDesc kDisFuncs[] = {
        {"test.disFn", "Dis Fn", "dis/Fn", "", 0x00990070u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER, 1u, 0u,
         KILN_SIG_U64, 8u, false, kDisTaps, 1u},
        {"test.disOther", "Dis Other", "dis/Other", "", 0x00990071u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_BEFORE, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
    };
    MockHost host;
    host.symbols["dis/Fn"] = host.image_base + 0xE0000;
    host.symbols["dis/Tap"] = host.image_base + 0xE0040;
    host.symbols["dis/Other"] = host.image_base + 0xE1000;
    GameFunctionsCore core(host.make_env(true), kDisFuncs, 2);
    const KilnGateFunctionsApi* api = core.table();
    if (!api) return;

    std::mutex lmu;
    std::vector<std::string> log;  // "N:<tag>" from on_disabled, "D:<tag>" from destroy_user
    struct Note {
        std::vector<std::string>* log;
        std::mutex* lmu;
        MockHost* host;
        const KilnGateFunctionsApi* api;
        const char* tag;
        KilnHandle seen = 0;
        size_t reports_seen = 0;
        KilnHandle unsubscribe_from_inside = 0;
        bool do_throw = false;
    };
    auto push = [](Note* n, const char* kind) {
        std::lock_guard l(*n->lmu);
        n->log->push_back(std::string(kind) + n->tag);
    };
    static auto push_s = push;
    const KilnGameFuncDisabledFn on_dis = [](KilnHandle h, void* u) {
        auto* n = static_cast<Note*>(u);
        n->seen = h;
        {
            std::lock_guard l(n->host->mu);
            n->reports_seen = n->host->fault_reports.size();
        }
        // Outside Kiln's locks: an unsubscribe from here must not deadlock.
        if (n->unsubscribe_from_inside) (void)n->api->unsubscribe(n->unsubscribe_from_inside);
        push_s(n, "N:");
        if (n->do_throw) throw 5;
    };
    const KilnGameFuncDestroyFn on_destroy = [](void* u) { push_s(static_cast<Note*>(u), "D:"); };
    auto note = [&](const char* tag) { return new Note{&log, &lmu, &host, api, tag}; };
    std::vector<std::unique_ptr<Note>> keep;
    auto sub = [&](KilnOwner owner, uint32_t func_id, uint32_t phase, Note* n, uint32_t size, bool with_dis) {
        keep.emplace_back(n);
        KilnGameFuncSubDesc d{};
        d.size = size;
        d.func_id = func_id;
        d.phase = phase;
        d.destroy_user = on_destroy;
        d.on_disabled = on_dis;  // present in memory; read only when size covers it
        if (!with_dis) d.on_disabled = nullptr;
        KilnHandle h = 0;
        const KilnResult rc = api->subscribe(owner, &d, [](KilnGameFuncCall*, void*) {}, n, &h);
        check(rc == KILN_OK, std::string("on_disabled: sub ") + n->tag);
        return h;
    };
    const uint32_t kFull = sizeof(KilnGameFuncSubDesc);
    const uint32_t kV1 = offsetof(KilnGameFuncSubDesc, on_disabled);
    check(kFull == 56 && kV1 == 48, "on_disabled: descriptor is 56 bytes, 48 before on_disabled");

    // Owner 5: BEFORE, AFTER (faults), tap, an old 48-byte BEFORE, and a BEFORE on another function.
    Note* nb = note("b5");
    Note* na = note("a5");
    Note* nt = note("t5");
    Note* nold = note("old5");
    Note* nx = note("x5");
    Note* n6 = note("a6");
    const KilnHandle hb = sub(5, 0x00990070u, KILN_GF_PHASE_BEFORE, nb, kFull, true);
    const KilnHandle ha = sub(5, 0x00990070u, KILN_GF_PHASE_AFTER, na, kFull, true);
    keep.emplace_back(nt);
    KilnGameFuncTapDesc td{};
    td.size = sizeof(td);
    td.func_id = 0x00990070u;
    td.tap_index = 0;
    td.mode = KILN_GF_TAP_OBSERVE;
    td.destroy_user = on_destroy;
    td.on_disabled = on_dis;
    KilnHandle ht = 0;
    check(api->subscribe_tap(5, &td, [](KilnRegisters*, uintptr_t, void*) {}, nt, &ht) == KILN_OK,
          "on_disabled: sub tap t5");
    sub(5, 0x00990070u, KILN_GF_PHASE_BEFORE, nold, kV1, true);  // 48 bytes: accepted, on_disabled never read
    const KilnHandle hx = sub(5, 0x00990071u, KILN_GF_PHASE_BEFORE, nx, kFull, true);
    sub(6, 0x00990070u, KILN_GF_PHASE_AFTER, n6, kFull, true);
    nb->unsubscribe_from_inside = hx;  // b5's on_disabled unsubscribes x5 (no on_disabled for that: an unsubscribe)
    {
        std::lock_guard l(host.mu);
        host.fault_sub_users.insert(na);
    }
    KilnCallFrame f{};
    check(api->invoke_hook_for_test(0x00990070u, &f, 0) == KILN_OK, "on_disabled: invoke with a faulting AFTER");

    std::vector<std::string> got;
    {
        std::lock_guard l(lmu);
        got = log;
    }
    auto pos = [&](const std::string& e) {
        const auto it = std::find(got.begin(), got.end(), e);
        return it == got.end() ? -1 : static_cast<int>(it - got.begin());
    };
    check(pos("N:b5") >= 0 && pos("N:a5") >= 0 && pos("N:t5") >= 0,
          "on_disabled: called for the faulting AFTER and its owner's BEFORE and tap");
    check(std::count_if(got.begin(), got.end(), [](const std::string& e) { return e.rfind("N:", 0) == 0; }) == 3,
          "on_disabled: called once each, and not for the 48-byte one, the other function, the other owner");
    check(nb->seen == hb && na->seen == ha && nt->seen == ht, "on_disabled: each gets its own handle and user");
    check(nb->reports_seen == 1 && na->reports_seen == 1 && nt->reports_seen == 1,
          "on_disabled: called after report_fault");
    check(pos("D:x5") >= 0, "on_disabled: ran outside Kiln's locks (it unsubscribed another subscription)");
    for (const char* t : {"b5", "a5", "t5"}) {
        const int d = pos(std::string("D:") + t);
        check(d < 0 || d > pos(std::string("N:") + t), std::string("on_disabled: before destroy_user for ") + t);
    }

    // 17b) Unsubscribe and revoke never call it.
    Note* nu = note("u7");
    Note* nr = note("r8");
    const KilnHandle hu = sub(7, 0x00990070u, KILN_GF_PHASE_AFTER, nu, kFull, true);
    sub(8, 0x00990070u, KILN_GF_PHASE_BEFORE, nr, kFull, true);
    check(api->unsubscribe(hu) == KILN_OK && api->revoke_owner(8) == 1, "on_disabled: unsubscribe + revoke");
    {
        std::lock_guard l(lmu);
        check(std::find(log.begin(), log.end(), "N:u7") == log.end() &&
                  std::find(log.begin(), log.end(), "N:r8") == log.end(),
              "on_disabled: never called for an unsubscribe or a revoke");
    }

    // 17c) An on_disabled that throws is ignored; the others still get theirs.
    Note* nthrow = note("th9");
    Note* nnext = note("nx9");
    nthrow->do_throw = true;
    sub(9, 0x00990070u, KILN_GF_PHASE_BEFORE, nthrow, kFull, true);
    sub(9, 0x00990070u, KILN_GF_PHASE_AFTER, nnext, kFull, true);
    {
        std::lock_guard l(host.mu);
        host.fault_sub_users.insert(nthrow);
    }
    check(api->invoke_hook_for_test(0x00990070u, &f, 0) == KILN_OK, "on_disabled: invoke with a throwing on_disabled");
    {
        std::lock_guard l(lmu);
        check(std::find(log.begin(), log.end(), "N:th9") != log.end() &&
                  std::find(log.begin(), log.end(), "N:nx9") != log.end(),
              "on_disabled: a throwing on_disabled is ignored and the group's others still run");
    }

    // 17d) Shorter than the v1 descriptor: refused.
    KilnGameFuncSubDesc shortd{};
    shortd.size = kV1 - 1;
    shortd.func_id = 0x00990070u;
    shortd.phase = KILN_GF_PHASE_BEFORE;
    KilnHandle hs = 0;
    check(api->subscribe(10, &shortd, [](KilnGameFuncCall*, void*) {}, nullptr, &hs) == KILN_ERR_INVALID_ARGUMENT,
          "on_disabled: 47-byte sub descriptor refused");
    KilnGameFuncTapDesc shortt = td;
    shortt.size = offsetof(KilnGameFuncTapDesc, on_disabled) - 1;
    check(api->subscribe_tap(10, &shortt, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &hs) ==
              KILN_ERR_INVALID_ARGUMENT,
          "on_disabled: 47-byte tap descriptor refused");
    KilnGameFuncTapDesc oldt = td;
    oldt.size = offsetof(KilnGameFuncTapDesc, on_disabled);
    oldt.destroy_user = nullptr;
    check(api->subscribe_tap(10, &oldt, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &hs) == KILN_OK,
          "on_disabled: 48-byte tap descriptor accepted");
    core.revoke_owner(5);
    core.revoke_owner(6);
    core.revoke_owner(9);
    core.revoke_owner(10);
}

// ---- Test 18: state() / tap_state() agree with info() / tap_info(); generated is_resolved() with and without them -----
void test_state_and_tap_state() {
    namespace gf = kiln::gate::functions;
    static const TapDesc kStTaps[] = {
        {"stTap", "st/Tap", "", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RAX, 0ull},
        {"stTapMissing", "st/TapMissing", "", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RAX, 0ull},
    };
    static const FuncDesc kStFuncs[] = {
        {"test.st", "St Fn", "st/Fn", "st.cap", 0x009900A0u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_BEFORE, 1u, 0u, KILN_SIG_U64, 8u, false, kStTaps, 2u},
        {"test.stMissing", "St Missing", "st/Missing", "", 0x009900A1u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_BEFORE, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
        {"test.stServer", "St Server", "st/Server", "", 0x009900A2u, KILN_GF_SIDE_SERVER, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_BEFORE, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
    };
    MockHost host;
    host.side = KILN_SIDE_CLIENT;
    host.symbols["st/Fn"] = host.image_base + 0xF0000;
    host.symbols["st/Tap"] = host.image_base + 0xF0040;
    host.symbols["st/Server"] = host.image_base + 0xF1000;
    GameFunctionsCore core(host.make_env(true), kStFuncs, 3);
    const KilnGateFunctionsApi* api = core.table();
    if (!api) return;
    check(api->header.size >= offsetof(KilnGateFunctionsApi, tap_state) + sizeof(api->tap_state) && api->state &&
              api->tap_state,
          "state: table carries state and tap_state");
    check(sizeof(KilnGateFunctionsApi) == 248 && offsetof(KilnGateFunctionsApi, state) == 160 &&
              offsetof(KilnGateFunctionsApi, tap_state) == 168 && offsetof(KilnGateFunctionsApi, address) == 176 &&
              offsetof(KilnGateFunctionsApi, tap_address) == 184 &&
              offsetof(KilnGateFunctionsApi, prepare_call) == 192 &&
              offsetof(KilnGateFunctionsApi, note_call_fault) == 200 && offsetof(KilnGateFunctionsApi, wrap) == 208 &&
              offsetof(KilnGateFunctionsApi, wrap_call) == 216,
          "state: appended after call_ex (160 -> 176 -> 208 -> 216 -> 248 bytes)");

    auto agree = [&](uint32_t id, const char* what) {
        KilnGameFuncInfo fi{};
        fi.size = sizeof(fi);
        check(api->info(id, &fi) == KILN_OK && api->state(id) == fi.state, std::string("state: agrees with info: ") + what);
        return fi.state;
    };
    auto tap_agree = [&](uint32_t id, uint32_t ti, const char* what) {
        KilnGameFuncTapInfo info{};
        info.size = sizeof(info);
        check(api->tap_info(id, ti, &info) == KILN_OK && api->tap_state(id, ti) == info.state,
              std::string("tap_state: agrees with tap_info: ") + what);
        return info.state;
    };
    check(api->state(0xDEAD0000u) == 0 && api->tap_state(0xDEAD0000u, 0) == 0 && api->tap_state(0x009900A0u, 9) == 0,
          "state: 0 for an unknown id or tap");
    check(agree(0x009900A2u, "wrong side") == KILN_GF_STATE_UNAVAILABLE, "state: wrong side -> UNAVAILABLE");
    check(agree(0x009900A1u, "missing symbol") == KILN_GF_STATE_UNRESOLVED, "state: missing symbol -> UNRESOLVED");
    check(!gf::is_resolved(0x009900A1u, api), "state: generated is_resolved false for UNRESOLVED");
    check(agree(0x009900A0u, "resolved") == KILN_GF_STATE_RESOLVED, "state: resolved -> RESOLVED");
    check(gf::is_resolved(0x009900A0u, api), "state: generated is_resolved true for RESOLVED");
    host.features["st.cap"] = false;
    check(agree(0x009900A0u, "capability off") == KILN_GF_STATE_UNAVAILABLE, "state: capability off -> UNAVAILABLE");
    check(tap_agree(0x009900A0u, 0, "capability off") == KILN_GF_STATE_UNAVAILABLE, "tap_state: capability off");
    host.features["st.cap"] = true;
    check(tap_agree(0x009900A0u, 1, "missing") == KILN_GF_STATE_UNRESOLVED, "tap_state: missing tap -> UNRESOLVED");
    KilnGameFuncSubDesc d{};
    d.size = sizeof(d);
    d.func_id = 0x009900A0u;
    d.phase = KILN_GF_PHASE_BEFORE;
    KilnHandle h = 0;
    check(api->subscribe(1, &d, [](KilnGameFuncCall*, void*) {}, nullptr, &h) == KILN_OK, "state: subscribe");
    check(agree(0x009900A0u, "hooked") == KILN_GF_STATE_HOOKED, "state: hooked -> HOOKED");
    KilnGameFuncTapDesc td{};
    td.size = sizeof(td);
    td.func_id = 0x009900A0u;
    td.tap_index = 0;
    td.mode = KILN_GF_TAP_OBSERVE;
    KilnHandle th = 0;
    check(api->subscribe_tap(1, &td, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &th) == KILN_OK,
          "tap_state: subscribe tap");
    check(tap_agree(0x009900A0u, 0, "hooked") == KILN_GF_STATE_HOOKED, "tap_state: hooked -> HOOKED");
    check(gf::is_tap_resolved(0x009900A0u, 0, api) && !gf::is_tap_resolved(0x009900A0u, 1, api),
          "tap_state: generated is_tap_resolved");

    // A core that predates state(): the generated helpers fall back to info() / tap_info().
    KilnGateFunctionsApi old = *api;
    old.header.size = offsetof(KilnGateFunctionsApi, state);
    old.state = nullptr;
    old.tap_state = nullptr;
    check(gf::is_resolved(0x009900A0u, &old) && !gf::is_resolved(0x009900A1u, &old) &&
              gf::is_tap_resolved(0x009900A0u, 0, &old) && !gf::is_tap_resolved(0x009900A0u, 1, &old),
          "state: generated helpers fall back to info() on a v1 table");
    // ... and do not read state() past a short header even when the slot holds something.
    old.state = [](uint32_t) -> uint32_t { return KILN_GF_STATE_HOOKED; };
    check(!gf::is_resolved(0x009900A1u, &old), "state: state() not read past header.size");
    core.revoke_owner(1);
}

// ---- Test 19: caller for direct continuation calls (F7) and overlap with the real patch length (F8) -----------------
void test_continuation_caller_and_patch_len() {
    static const TapDesc kPlTaps[] = {
        {"near", "pl/Near", "", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RAX, 0ull},
        {"far", "pl/Far", "", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RAX, 0ull},
    };
    static const FuncDesc kPlFuncs[] = {
        {"test.pl", "Pl Fn", "pl/Fn", "", 0x009900B0u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_ADVANCED, KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER, 1u, 0u,
         KILN_SIG_U64, 8u, false, kPlTaps, 2u},
    };
    MockHost host;
    const uintptr_t kFn = host.image_base + 0xF8000;
    host.symbols["pl/Fn"] = kFn;
    host.symbols["pl/Near"] = kFn + 8;   // inside a 14-byte entry patch
    host.symbols["pl/Far"] = kFn + 14;   // just past it
    host.patch_lens[kFn] = 14;           // what the entry install overwrites
    GameFunctionsCore core(host.make_env(true), kPlFuncs, 1);
    const KilnGateFunctionsApi* api = core.table();
    if (!api) return;

    // F7: unhooked, BYPASS_ALL calls the target itself: no caller to change.
    KilnCallFrame frame{};
    check(api->call_ex(1, 0x009900B0u, &frame, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_OK &&
              host.last_call_target == kFn && host.caller_exchanges.empty(),
          "caller: unhooked BYPASS_ALL calls the target and leaves callers alone");

    KilnGameFuncSubDesc d{};
    d.size = sizeof(d);
    d.func_id = 0x009900B0u;
    d.phase = KILN_GF_PHASE_BEFORE;
    KilnHandle h = 0;
    check(api->subscribe(1, &d, [](KilnGameFuncCall*, void*) {}, nullptr, &h) == KILN_OK, "caller: subscribe");
    KilnGameFuncInfo fi{};
    fi.size = sizeof(fi);
    check(api->info(0x009900B0u, &fi) == KILN_OK && fi.state == KILN_GF_STATE_HOOKED, "caller: hooked");
    const KilnHandle entry_link = host.next_hook_handle - 1;
    {
        std::lock_guard l(host.mu);
        host.link_callers[entry_link] = 0xC0FFEEu;  // an outer game call's caller, recorded by the entry stub
    }
    uintptr_t seen = 1;
    host.call_with_frame_hook = [&](uintptr_t, KilnCallFrame* f, uint32_t) {
        std::lock_guard l(host.mu);
        seen = host.link_callers[entry_link];
        f->rax = 3;
        return true;
    };
    check(api->call_ex(1, 0x009900B0u, &frame, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_OK &&
              host.last_call_target == kFn + 0x10000000ull,
          "caller: hooked BYPASS_ALL calls the continuation");
    check(seen == 0, "caller: links after the multiplexer read caller 0 during a BYPASS_ALL continuation call");
    {
        std::lock_guard l(host.mu);
        check(host.link_callers[entry_link] == 0xC0FFEEu, "caller: the outer caller is restored after BYPASS_ALL");
    }
    seen = 1;
    check(api->call_ex(1, 0x009900B0u, &frame, 1000, KILN_GF_CALL_EX_DOWNSTREAM) == KILN_OK && seen == 0,
          "caller: links after the multiplexer read caller 0 during a DOWNSTREAM continuation call");
    {
        std::lock_guard l(host.mu);
        check(host.link_callers[entry_link] == 0xC0FFEEu, "caller: the outer caller is restored after DOWNSTREAM");
    }
    host.call_with_frame_hook = nullptr;

    // F8: the entry's patch is 14 bytes: a tap 8 bytes in is refused, one 14 bytes in is not.
    KilnGameFuncTapDesc td{};
    td.size = sizeof(td);
    td.func_id = 0x009900B0u;
    td.tap_index = 0;
    td.mode = KILN_GF_TAP_OBSERVE;
    KilnHandle th = 0;
    check(api->subscribe_tap(2, &td, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &th) == KILN_ERR_UNAVAILABLE,
          "patch_len: tap inside the entry's 14-byte patch refused");
    td.tap_index = 1;
    check(api->subscribe_tap(2, &td, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &th) == KILN_OK,
          "patch_len: tap right after the entry's 14-byte patch allowed");
    core.revoke_owner(1);
    core.revoke_owner(2);
}

// ---- Test 20: the generated builders' on_disabled argument, and AfterEvent::unwinding() ------------------------------
void test_generated_on_disabled() {
    namespace gf = kiln::gate::functions;
    MockHost host;
    host.side = KILN_SIDE_CLIENT;
    host.symbols["ui/GameUiFrame"] = host.image_base + 0x10000;
    host.symbols["preview/UiSlotHook"] = host.image_base + 0x10047;
    GameFunctionsCore core(host.make_env(true));
    const KilnGateFunctionsApi* api = core.table();
    if (!api) return;
    int before_dis = 0, after_dis = 0, tap_dis = 0, plain_ran = 0;
    KilnHandle before_seen = 0;
    bool after_unwinding = true;
    auto sb = gf::ui::gameUiFrame::before(api, 7, [&](gf::ui::gameUiFrame::BeforeEvent&) {}, 0, 0, nullptr,
                                          [&](KilnHandle h) {
                                              ++before_dis;
                                              before_seen = h;
                                          });
    auto sa = gf::ui::gameUiFrame::after(
        api, 7, [&](gf::ui::gameUiFrame::AfterEvent& ev) { after_unwinding = ev.unwinding(); }, 0, 0, nullptr,
        [&](KilnHandle) { ++after_dis; });
    auto st = gf::ui::gameUiFrame::tap_slotLoaded::observe(
        api, 7, [&](const gf::ui::gameUiFrame::tap_slotLoaded::Event&) {}, 0, 0, nullptr, [&](KilnHandle) { ++tap_dis; });
    auto sp = gf::ui::gameUiFrame::before(api, 8, [&](gf::ui::gameUiFrame::BeforeEvent&) { ++plain_ran; });
    check(sb.ok() && sa.ok() && st.ok() && sp.ok(), "gen on_disabled: subscribed (with and without on_disabled)");
    KilnCallFrame f{};
    check(api->invoke_hook_for_test(0x00360001u, &f, 0) == KILN_OK && !after_unwinding && plain_ran == 1,
          "gen on_disabled: plain call; AfterEvent::unwinding() false");
    host.fault_next_sub = true;  // owner 7's BEFORE runs first (same priority, subscribed first)
    check(api->invoke_hook_for_test(0x00360001u, &f, 0) == KILN_OK, "gen on_disabled: call with a faulting BEFORE");
    check(before_dis == 1 && after_dis == 1 && tap_dis == 1 && before_seen == sb.handle(),
          "gen on_disabled: the generated callable ran once for each of the owner's subscriptions, with its handle");
    check(plain_ran == 2, "gen on_disabled: another owner's subscription keeps running");
}

}  // namespace

// ---- The local input observation's observers (kiln.internal.client.aim) ----------------------------------------------
// client.inputWriter#inputObserved has two observers: kiln.rules' read-only camera check (rules.cpp,
// "rules/client.CameraInput", priority 0), which compares the game's own input camera with the camera object, and
// kiln.client's link (services/client.cpp kInputObservedPriority, -1), whose last consumer writes the input camera for
// kiln.camera's AimToo. The check must run first, whichever subscribed first (kiln.rules at its start, kiln.client at
// the first building, game input or aim use): a tap's observers run by priority, highest first.
void test_input_observed_order() {
    namespace gf = kiln::gate::functions;
    using Tap = gf::client::inputWriter::tap_inputObserved;
    MockHost host;
    host.side = KILN_SIDE_CLIENT;
    host.symbols["client/InputWriter"] = host.image_base + 0x3af340;
    host.symbols["client/InputObserved"] = host.image_base + 0x3af55f;
    GameFunctionsCore core(host.make_env(true));
    const KilnGateFunctionsApi* api = core.table();
    check(api && Tap::is_resolved(api), "input order: client.inputWriter#inputObserved resolves");
    if (!api) return;
    static std::string log;
    for (int round = 0; round < 2; ++round) {
        log.clear();
        gf::Subscription client, rules;
        auto sub_client = [&] {
            client = Tap::observe(api, 0, [](const Tap::Event&) { log += "client;"; }, -1, 0, "kiln.client/InputObserved");
        };
        auto sub_rules = [&] {
            rules = Tap::observe(api, 7, [](const Tap::Event&) { log += "rules;"; }, 0, 0, "rules/client.CameraInput");
        };
        if (round == 0) {
            sub_client();
            sub_rules();
        } else {
            sub_rules();
            sub_client();
        }
        check(client && rules, "input order: both observers subscribed");
        KilnRegisters regs{};
        check(api->trigger_tap_for_test(gf::client::inputWriter::kStableId, Tap::kTapIndex, &regs, 0) == KILN_OK, "input order: tap triggered");
        check(log == "rules;client;", round == 0 ? "input order: the camera check reads first though kiln.client subscribed first"
                                                 : "input order: the camera check reads first when it subscribed first");
    }
}

// ---- Test 16 (gfz-order): the multiplexer link's catalog order and its owner aliases --------------------------------
// Before gameFunctions, Kiln's services installed kiln.hooks links under their own owner names and pinned their order:
// kiln.gameplay's hooks before kiln.set/kiln.shroudforge/kiln.npcai and after kiln.creatures/kiln.build/kiln.rules,
// kiln.decisions' mid links at 100, the camera's and kiln.repl's at -100. The multiplexer installs one owner-0 link per
// function or tap: game_functions_link.h gives it the catalog's order, and the core names every Kiln-side subscriber
// to the host (add_link_alias) so the link answers to that service's name in other links' before/after.
void test_link_order_and_aliases() {
    namespace gfl = kiln::gate::game_functions;
    auto fn_of = [](const char* id) -> const FuncDesc* {
        for (uint32_t i = 0; i < kFunctionCount; ++i)
            if (kFunctions[i].id && std::strcmp(kFunctions[i].id, id) == 0) return &kFunctions[i];
        return nullptr;
    };
    auto tap_of = [](const FuncDesc* fd, const char* name) -> uint32_t {
        for (uint32_t i = 0; fd && i < fd->tap_count; ++i)
            if (std::strcmp(fd->taps[i].name, name) == 0) return i;
        return UINT32_MAX;
    };
    const std::string gp_before = "kiln.set,kiln.shroudforge,kiln.npcai";
    const std::string gp_after = "kiln.creatures,kiln.build,kiln.rules";
    for (const char* id : {"gameplay.placeBlueprint", "gameplay.dismantleBlock", "gameplay.dismantleBlock2",
                           "gameplay.pickUpProp", "gameplay.craftRecipe", "gameplay.terraformImpact",
                           "gameplay.queueSpawn"}) {
        const FuncDesc* fd = fn_of(id);
        check(fd != nullptr, std::string("catalog has ") + id);
        if (!fd) continue;
        const auto o = gfl::entry_link_order(*fd);
        check(o.label == id && o.priority == 0 && o.before == gp_before && o.after == gp_after,
              std::string("order: ") + id + "'s link keeps kiln.gameplay's pins (before \"" + o.before + "\", after \"" +
                  o.after + "\")");
    }
    const FuncDesc* prop = fn_of("gameplay.placeProp");
    for (const char* tap : {"body", "done", "doneFalse"}) {
        const uint32_t ti = tap_of(prop, tap);
        check(ti != UINT32_MAX, std::string("catalog has gameplay.placeProp#") + tap);
        if (ti == UINT32_MAX) continue;
        const auto o = gfl::tap_link_order(*prop, ti);
        check(o.label == std::string("gameplay.placeProp#") + tap && o.before == gp_before && o.after == gp_after,
              std::string("order: gameplay.placeProp#") + tap + "'s mid link keeps kiln.gameplay's pins");
    }
    // kiln.gameplay.hammer's mid link had no pins, nor has the entry of a function nobody pinned
    const FuncDesc* bp = fn_of("gameplay.placeBlueprint");
    const uint32_t mat = tap_of(bp, "placeBlueprintMaterial");
    if (mat != UINT32_MAX) {
        const auto o = gfl::tap_link_order(*bp, mat);
        check(o.label == "gameplay.placeBlueprint#placeBlueprintMaterial" && o.priority == 0 && o.before.empty() &&
                  o.after.empty(), "order: the hammer's tap link stays unpinned");
    }
    if (const FuncDesc* frame = fn_of("ui.gameUiFrame")) {
        const auto o = gfl::entry_link_order(*frame);
        check(o.label == "ui.gameUiFrame" && o.priority == 0 && o.before.empty() && o.after.empty(),
              "order: an entry without a catalog order is labelled only");
    }
    struct PrioTap {
        const char* fn;
        const char* tap;
        int32_t priority;
    };
    for (const PrioTap& p : {PrioTap{"combat.deathProgram", "deathBoundary", 100}, PrioTap{"decisions.pickupInRange", "entry", 100},
                             PrioTap{"camera.renderFovSelected", "fovSelected", -100},
                             PrioTap{"camera.visualFrameReady", "frameReady", -100},
                             PrioTap{"net.serverReceive", "machineDispatch", -100},
                             PrioTap{"net.serverReceive", "playerDispatch", -100},
                             PrioTap{"net.clientReceive", "machineDispatch", -100},
                             PrioTap{"net.clientReceive", "playerDispatch", -100},
                             // one place in dynamic_render_model: hiding reads the creature's own model GUID, then the
                             // model link may put the chosen one in its place, whoever subscribed first
                             PrioTap{"visuals.dynamicRenderModel", "attachmentHide", 0},
                             PrioTap{"visuals.dynamicRenderModel", "creatureModel", -100}}) {
        const FuncDesc* fd = fn_of(p.fn);
        const uint32_t ti = tap_of(fd, p.tap);
        check(ti != UINT32_MAX, std::string("catalog has ") + p.fn + "#" + p.tap);
        if (ti == UINT32_MAX) continue;
        const auto o = gfl::tap_link_order(*fd, ti);
        check(o.priority == p.priority && o.before.empty() && o.after.empty(),
              std::string("order: ") + p.fn + "#" + p.tap + " keeps its service's priority " + std::to_string(p.priority) +
                  " (got " + std::to_string(o.priority) + ")");
    }

    // Aliases: the core names each Kiln-side subscriber (service, Kiln plugin, kiln.* child owner) and the link it
    // subscribed through, after the subscription is in. Not advanced mods, not owner 0, not a refused subscription.
    static const TapDesc kAliasTaps[] = {
        {"aliasTap", "alias/Tap", "", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RAX, 0ull},
    };
    static const FuncDesc kAliasFuncs[] = {
        {"test.aliased", "Aliased Fn", "alias/Fn", "", 0x00990050u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_ADVANCED, KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER,
         1u, 0u, KILN_SIG_U64, 8u, false, kAliasTaps, 1u},
        {"test.capped", "Capped Fn", "alias/Capped", "test.cap_off", 0x00990051u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_BEFORE, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
    };
    struct Rec {
        std::mutex mu;
        std::vector<std::pair<KilnHandle, std::string>> calls;
    };
    static Rec rec;
    {
        std::lock_guard l(rec.mu);
        rec.calls.clear();
    }
    MockHost host;
    host.symbols["alias/Fn"] = host.image_base + 0xC0000;
    host.symbols["alias/Tap"] = host.image_base + 0xC0040;
    host.symbols["alias/Capped"] = host.image_base + 0xC0100;
    host.features["test.cap_off"] = false;
    host.owner_names[10] = "service:kiln-gameplay.dll";
    host.owner_names[20] = "kiln.rules.tuning";
    host.owner_names[30] = "emf:coolmod";
    host.advanced_mod_owners.insert(30);
    GameFunctionsEnv env = host.make_env(true);
    env.add_link_alias = [](void*, KilnHandle link, std::string_view name) {
        std::lock_guard l(rec.mu);
        rec.calls.emplace_back(link, std::string(name));
    };
    GameFunctionsCore core(env, kAliasFuncs, 2);
    const KilnGateFunctionsApi* api = core.table();
    auto calls = [] {
        std::lock_guard l(rec.mu);
        return rec.calls;
    };
    KilnGameFuncSubDesc d{};
    d.size = sizeof(d);
    d.func_id = 0x00990050u;
    d.phase = KILN_GF_PHASE_BEFORE;
    auto noop = [](KilnGameFuncCall*, void*) {};
    KilnHandle h0 = 0, h10 = 0, h20 = 0, h30 = 0, hcap = 0, ht = 0;
    check(api->subscribe(0, &d, noop, nullptr, &h0) == KILN_OK, "alias: owner 0 subscribes (installs the link)");
    check(host.entry_hook_installs == 1 && calls().empty(), "alias: owner 0 (\"kiln\", the link's own owner) adds none");
    const KilnHandle entry_link = host.next_hook_handle - 1;
    check(api->subscribe(10, &d, noop, nullptr, &h10) == KILN_OK, "alias: a Kiln service subscribes");
    auto c = calls();
    check(c.size() == 1 && c[0].first == entry_link && c[0].second == "service:kiln-gameplay.dll",
          "alias: the service's name goes to the entry link it subscribed through");
    d.phase = KILN_GF_PHASE_AFTER;
    check(api->subscribe(20, &d, noop, nullptr, &h20) == KILN_OK, "alias: a kiln.* child owner subscribes");
    check(api->subscribe(30, &d, noop, nullptr, &h30) == KILN_OK, "alias: an advanced mod subscribes");
    c = calls();
    check(c.size() == 2 && c[1].first == entry_link && c[1].second == "kiln.rules.tuning",
          "alias: the child owner's name too; the advanced mod's not");
    check(host.entry_hook_installs == 1, "alias: one physical link for every subscriber");
    KilnGameFuncSubDesc dc{};
    dc.size = sizeof(dc);
    dc.func_id = 0x00990051u;
    dc.phase = KILN_GF_PHASE_BEFORE;
    check(api->subscribe(10, &dc, noop, nullptr, &hcap) == KILN_ERR_UNAVAILABLE && calls().size() == 2,
          "alias: a refused subscription (capability off) adds none");
    KilnGameFuncTapDesc td{};
    td.size = sizeof(td);
    td.func_id = 0x00990050u;
    td.tap_index = 0;
    td.mode = KILN_GF_TAP_OBSERVE;
    check(api->subscribe_tap(10, &td, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &ht) == KILN_OK,
          "alias: the service subscribes to the tap");
    c = calls();
    check(host.tap_hook_installs == 1 && c.size() == 3 && c[2].first == host.next_hook_handle - 1 &&
              c[2].first != entry_link && c[2].second == "service:kiln-gameplay.dll",
          "alias: a tap subscription names the tap's own link");
    for (KilnHandle h : {h0, h10, h20, h30, ht}) api->unsubscribe(h);
    check(calls().size() == 3, "alias: unsubscribing removes no alias (the link's order stays put)");

    // Review-Z F1: a "kiln."-named owner is Kiln-side for the stability tiers, but a plugin or native mod can name its
    // owner so through the public KilnApi. The host's owner_may_alias refuses those: such an owner would make the link
    // answer to "kiln.set" in other links' before/after, and 32 of them would fill the link's aliases.
    {
        static std::set<KilnOwner> external;
        external = {40};
        MockHost host2;
        host2.symbols["alias/Fn"] = host2.image_base + 0xC0000;
        host2.symbols["alias/Tap"] = host2.image_base + 0xC0040;
        host2.symbols["alias/Capped"] = host2.image_base + 0xC0100;
        host2.owner_names[20] = "kiln.rules.tuning";
        host2.owner_names[40] = "kiln.set";
        GameFunctionsEnv env2 = host2.make_env(true);
        env2.add_link_alias = env.add_link_alias;
        env2.owner_may_alias = [](void*, KilnOwner o) { return external.count(o) == 0; };
        GameFunctionsCore core2(env2, kAliasFuncs, 2);
        const KilnGateFunctionsApi* api2 = core2.table();
        {
            std::lock_guard l(rec.mu);
            rec.calls.clear();
        }
        KilnGameFuncSubDesc d2{};
        d2.size = sizeof(d2);
        d2.func_id = 0x00990050u;
        d2.phase = KILN_GF_PHASE_BEFORE;
        KilnHandle h40 = 0, h20b = 0;
        check(api2->subscribe(40, &d2, noop, nullptr, &h40) == KILN_OK && calls().empty(),
              "alias: an external owner named kiln.set subscribes, but claims no alias");
        check(api2->subscribe(20, &d2, noop, nullptr, &h20b) == KILN_OK && calls().size() == 1 &&
                  calls()[0].second == "kiln.rules.tuning",
              "alias: a kiln.* owner Kiln made still claims its own");
        for (KilnHandle h : {h40, h20b}) api2->unsubscribe(h);
    }
}

// ---- Test 22: Epoch-cached capability check (cached hit, invalidation on bump, uncached fallback, TSan) -------------
void test_epoch_cached_capabilities() {
    static const TapDesc kCapTaps[] = {
        {"capTap", "cap/Tap", "cap.tap", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RAX, 0ull},
    };
    static const FuncDesc kCapFuncs[] = {
        {"test.capFn", "Cap Fn", "cap/Fn", "cap.main", 0x00990100u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE, 1u, 0u, KILN_SIG_U64, 8u, false, kCapTaps, 1u},
    };
    struct CapCtx {
        MockHost host;
        std::atomic<uint64_t> epoch{1};
        std::atomic<bool> main_on{true};
        std::atomic<bool> tap_on{true};
        std::atomic<int> main_queries{0};
        std::atomic<int> tap_queries{0};
    } c;
    c.host.symbols["cap/Fn"] = c.host.image_base + 0x110000;
    c.host.symbols["cap/Tap"] = c.host.image_base + 0x110040;

    GameFunctionsEnv env = c.host.make_env(true);
    env.ctx = &c;
    env.resolve_symbol = [](void* p, std::string_view name, uintptr_t* out) -> bool {
        auto* x = static_cast<CapCtx*>(p);
        auto it = x->host.symbols.find(std::string(name));
        if (it == x->host.symbols.end()) return false;
        *out = it->second;
        return true;
    };
    env.feature_version = [](void* p) -> uint64_t {
        return static_cast<CapCtx*>(p)->epoch.load(std::memory_order_acquire);
    };
    env.feature_on = [](void* p, std::string_view cap) -> bool {
        auto* x = static_cast<CapCtx*>(p);
        if (cap == "cap.main") {
            x->main_queries.fetch_add(1, std::memory_order_relaxed);
            return x->main_on.load(std::memory_order_acquire);
        }
        if (cap == "cap.tap") {
            x->tap_queries.fetch_add(1, std::memory_order_relaxed);
            return x->tap_on.load(std::memory_order_acquire);
        }
        return true;
    };
    env.call_with_frame = [](void*, uintptr_t, KilnCallFrame* f, uint32_t) -> bool {
        f->rax = 77;
        return true;
    };

    GameFunctionsCore core(env, kCapFuncs, 1);
    const KilnGateFunctionsApi* api = core.table();
    KilnCallFrame frame{};
    uintptr_t tgt = 0;
    for (int i = 0; i < 100; ++i) {
        check(api->state(0x00990100u) == KILN_GF_STATE_RESOLVED, "cap-cache: state resolved");
        check(api->address(0x00990100u) == c.host.image_base + 0x110000, "cap-cache: address resolved");
        check(api->call(0, 0x00990100u, &frame) == KILN_OK, "cap-cache: call ok");
        check(api->prepare_call(0, 0x00990100u, 0, 0, &tgt) == KILN_OK && tgt == c.host.image_base + 0x110000,
              "cap-cache: prepare_call ok");
        check(api->tap_state(0x00990100u, 0) == KILN_GF_STATE_RESOLVED, "cap-cache: tap_state resolved");
        check(api->tap_address(0x00990100u, 0) == c.host.image_base + 0x110040, "cap-cache: tap_address resolved");
    }
    check(c.main_queries.load() == 1 && c.tap_queries.load() == 1,
          "cap-cache: 100 calls queried feature_on exactly ONCE per func/tap");

    // Flip backing state and bump epoch: invalidates cache cleanly.
    c.main_on.store(false, std::memory_order_release);
    c.tap_on.store(false, std::memory_order_release);
    c.epoch.fetch_add(1, std::memory_order_release);
    check(api->state(0x00990100u) == KILN_GF_STATE_UNAVAILABLE && api->address(0x00990100u) == 0 &&
              api->call(0, 0x00990100u, &frame) == KILN_ERR_UNAVAILABLE &&
              api->prepare_call(0, 0x00990100u, 0, 0, &tgt) == KILN_ERR_UNAVAILABLE,
          "cap-cache: epoch bump invalidates func cache -> UNAVAILABLE");
    check(api->tap_state(0x00990100u, 0) == KILN_GF_STATE_UNAVAILABLE && api->tap_address(0x00990100u, 0) == 0,
          "cap-cache: epoch bump invalidates tap cache -> UNAVAILABLE");
    check(c.main_queries.load() == 2 && c.tap_queries.load() == 2, "cap-cache: queried once more after epoch bump");

    // Concurrent multi-thread epoch bumps and reads (TSan check).
    std::atomic<bool> stop{false};
    std::thread writer([&] {
        for (int i = 0; i < 200; ++i) {
            c.main_on.store((i & 1) == 0, std::memory_order_release);
            c.epoch.fetch_add(1, std::memory_order_release);
        }
        stop.store(true, std::memory_order_release);
    });
    std::vector<std::thread> readers;
    for (int t = 0; t < 4; ++t) {
        readers.emplace_back([&] {
            while (!stop.load(std::memory_order_acquire)) {
                (void)api->state(0x00990100u);
                (void)api->address(0x00990100u);
            }
        });
    }
    writer.join();
    for (auto& r : readers) r.join();

    // Uncached fallback when feature_version == nullptr: immediate flip without any epoch bump.
    c.main_queries.store(0);
    c.main_on.store(true);
    GameFunctionsEnv uncached_env = env;
    uncached_env.feature_version = nullptr;
    GameFunctionsCore ucore(uncached_env, kCapFuncs, 1);
    const KilnGateFunctionsApi* uapi = ucore.table();
    check(uapi->state(0x00990100u) == KILN_GF_STATE_RESOLVED, "cap-uncached: initially resolved");
    c.main_on.store(false);
    check(uapi->state(0x00990100u) == KILN_GF_STATE_UNAVAILABLE, "cap-uncached: sees flip immediately with feature_version==null");
    check(c.main_queries.load() >= 2, "cap-uncached: bypasses cache");
}

// ---- Test 23: Flat LUT + sparse test IDs ----------------------------------------------------------------------------
void test_flat_lut_and_sparse_ids() {
    static const FuncDesc kSparseFuncs[] = {
        {"sp.dense1", "Dense 1", "sp/D1", "", 0x00360001u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_CALL, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
        {"sp.dense2", "Dense 2", "sp/D2", "", 0x00360005u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_CALL, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
        {"sp.low", "Low", "sp/Low", "", 0x00000001u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_CALL, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
        {"sp.high", "High", "sp/High", "", 0x7FFFFFFEu, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_CALL, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
    };
    MockHost host;
    host.symbols["sp/D1"] = host.image_base + 0x120000;
    host.symbols["sp/D2"] = host.image_base + 0x120100;
    host.symbols["sp/Low"] = host.image_base + 0x120200;
    host.symbols["sp/High"] = host.image_base + 0x120300;
    GameFunctionsCore core(host.make_env(true), kSparseFuncs, 4);
    const KilnGateFunctionsApi* api = core.table();
    check(api->address(0x00360001u) == host.image_base + 0x120000 &&
              api->address(0x00360005u) == host.image_base + 0x120100 &&
              api->address(0x00000001u) == host.image_base + 0x120200 &&
              api->address(0x7FFFFFFEu) == host.image_base + 0x120300,
          "lut: dense and wide-gap sparse stable_ids all resolve cleanly");
    check(api->address(0u) == 0 && api->address(0x00360002u) == 0 && api->address(0xFFFFFFFFu) == 0,
          "lut: unknown / gap / zero stable_ids return 0");
}

// ---- Test 24: Asymmetric EBR unwind safety + reached_by_cancel skipped-inactive-BEFORE fix --------------------------
void test_ebr_unwind_safety_and_reached_by_cancel_fix() {
    static const FuncDesc kFixFuncs[] = {
        {"fix.cancel", "Fix Cancel", "fix/Cancel", "", 0x00990200u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE,
         KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER | KILN_GF_MODE_CANCEL, 1u, 0u, KILN_SIG_U64, 8u,
         false, nullptr, 0u},
        {"fix.other", "Fix Other", "fix/Other", "", 0x00990201u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_BEFORE, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
    };
    MockHost host;
    host.symbols["fix/Cancel"] = host.image_base + 0x130000;
    host.symbols["fix/Other"] = host.image_base + 0x130100;
    GameFunctionsCore core(host.make_env(true), kFixFuncs, 2);
    const KilnGateFunctionsApi* api = core.table();

    // 24a) EBR unwind safety: destroy_user must NOT execute inside ~ReadGuard while unwinding an exception!
    struct UnwindProbe {
        int destroyed = 0;
        int destroyed_while_unwinding = 0;
    } probe;
    KilnGameFuncSubDesc du{};
    du.size = sizeof(du);
    du.func_id = 0x00990201u;
    du.phase = KILN_GF_PHASE_BEFORE;
    du.destroy_user = [](void* u) {
        auto* p = static_cast<UnwindProbe*>(u);
        ++p->destroyed;
        if (std::uncaught_exceptions() > 0) ++p->destroyed_while_unwinding;
    };
    KilnHandle h_other = 0;
    check(api->subscribe(1, &du, [](KilnGameFuncCall*, void*) {}, &probe, &h_other) == KILN_OK, "ebr-unwind: sub other");

    struct UnsubInBefore {
        const KilnGateFunctionsApi* api;
        KilnHandle target;
    } uib{api, h_other};
    KilnGameFuncSubDesc db{};
    db.size = sizeof(db);
    db.func_id = 0x00990200u;
    db.phase = KILN_GF_PHASE_BEFORE;
    KilnHandle h_uib = 0;
    check(api->subscribe(2, &db, [](KilnGameFuncCall*, void* u) {
        auto* x = static_cast<UnsubInBefore*>(u);
        (void)x->api->unsubscribe(x->target);  // retires plan while outer ReadGuard is active
    }, &uib, &h_uib) == KILN_OK, "ebr-unwind: sub unsub-in-before");

    struct EbrUnwindEx {
        int code;
    };
    KilnHandle fh = 0;
    check(api->set_fake(0x00990200u, [](KilnCallFrame*, void*) -> KilnResult { throw EbrUnwindEx{99}; }, nullptr, &fh) == KILN_OK,
          "ebr-unwind: set throwing fake");
    KilnCallFrame f{};
    int caught = 0;
    try {
        (void)api->invoke_hook_for_test(0x00990200u, &f, 0);
    } catch (const EbrUnwindEx& ex) {
        caught = ex.code;
    }
    check(caught == 99 && probe.destroyed_while_unwinding == 0,
          "ebr-unwind: destroy_user never ran during exception stack unwind");
    api->clear_fake(fh);
    api->unsubscribe(h_uib);
    check(probe.destroyed == 1, "ebr-unwind: retired object cleanly reclaimed after unwind");

    // 24b) reached_by_cancel skipped-inactive-BEFORE fix:
    // Owner 5 has BEFORE@300 (will be unsubscribed mid-call BEFORE it runs!), BEFORE@50 (active, below cancel),
    // AFTER@10 and AFTER@400. Owner 6 cancels at prio 100.
    // Owner 7 has ONLY BEFORE@300 (unsubscribed mid-call!) + AFTER@10 + AFTER@400 -> becomes positional!
    std::vector<std::string> log;
    struct Ctx {
        const KilnGateFunctionsApi* api;
        std::vector<std::string>* log;
        const char* tag;
        bool cancel = false;
        KilnHandle unsub1 = 0;
        KilnHandle unsub2 = 0;
    };
    std::vector<std::unique_ptr<Ctx>> ctxs;
    auto add = [&](KilnOwner owner, uint32_t phase, int32_t prio, const char* tag, bool do_cancel = false) -> KilnHandle {
        ctxs.push_back(std::make_unique<Ctx>(Ctx{api, &log, tag, do_cancel}));
        KilnGameFuncSubDesc d{};
        d.size = sizeof(d);
        d.func_id = 0x00990200u;
        d.phase = phase;
        d.priority = prio;
        KilnHandle h = 0;
        check(api->subscribe(owner, &d, [](KilnGameFuncCall* c, void* u) {
            auto* x = static_cast<Ctx*>(u);
            x->log->push_back(x->tag);
            if (x->unsub1) (void)x->api->unsubscribe(x->unsub1);
            if (x->unsub2) (void)x->api->unsubscribe(x->unsub2);
            if (x->cancel) c->flags |= KILN_GF_CALL_CANCELLED;
        }, ctxs.back().get(), &h) == KILN_OK, std::string("cancel-fix: sub ") + tag);
        return h;
    };
    const KilnHandle h_outer = add(4, KILN_GF_PHASE_BEFORE, 500, "B4");
    Ctx* outer_ctx = ctxs.back().get();
    const KilnHandle hb5_hi = add(5, KILN_GF_PHASE_BEFORE, 300, "B5hi");
    const KilnHandle hb7_hi = add(7, KILN_GF_PHASE_BEFORE, 300, "B7hi");
    add(6, KILN_GF_PHASE_BEFORE, 100, "B6", true);
    add(5, KILN_GF_PHASE_BEFORE, 50, "B5lo");
    add(5, KILN_GF_PHASE_AFTER, 10, "A5lo");
    add(5, KILN_GF_PHASE_AFTER, 400, "A5hi");
    add(7, KILN_GF_PHASE_AFTER, 10, "A7lo");
    add(7, KILN_GF_PHASE_AFTER, 400, "A7hi");
    outer_ctx->unsub1 = hb5_hi;
    outer_ctx->unsub2 = hb7_hi;
    (void)h_outer;

    KilnCallFrame cf{};
    check(api->invoke_hook_for_test(0x00990200u, &cf, 0) == KILN_OK, "cancel-fix: invoke");
    // Expected: B4 runs & unsubscribes B5hi + B7hi -> both skipped -> B6 cancels ->
    // Owner 5 had NO BEFORE run and still has active B5lo below cancel -> NEITHER A5lo nor A5hi runs!
    // Owner 7 had NO active BEFORE left -> positional: A7hi (400 > 100) runs, A7lo (10 < 100) skipped!
    const std::vector<std::string> want = {"B4", "B6", "A7hi"};
    check(log == want, "cancel-fix: skipped-inactive BEFORE never falsely marks owner as reached");
    for (KilnOwner o : {4u, 5u, 6u, 7u}) api->revoke_owner(o);
}

// ---- Test 24c: ObserveOnly / Empty plans: no reclaim while an exception unwinds out of the original ----------------
void test_ebr_unwind_observe_only_and_empty() {
    static const FuncDesc kUwFuncs[] = {
        {"uw.observe", "Uw Observe", "uw/Observe", "", 0x00990210u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE, 1u, 0u, KILN_SIG_U64,
         8u, false, nullptr, 0u},
        {"uw.empty", "Uw Empty", "uw/Empty", "", 0x00990211u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr,
         0u},
        {"uw.other", "Uw Other", "uw/Other", "", 0x00990212u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_BEFORE, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
    };
    MockHost host;
    host.symbols["uw/Observe"] = host.image_base + 0x131000;
    host.symbols["uw/Empty"] = host.image_base + 0x131100;
    host.symbols["uw/Other"] = host.image_base + 0x131200;
    GameFunctionsCore core(host.make_env(true), kUwFuncs, 3);
    const KilnGateFunctionsApi* api = core.table();

    struct Probe {
        int destroyed = 0;
        int destroyed_while_unwinding = 0;
    };
    struct UwEx {};
    struct FakeCtx {
        const KilnGateFunctionsApi* api = nullptr;
        KilnHandle victim = 0;  // unsubscribed (its plan retired) inside the guard, then the fake throws
    };
    auto destroy = [](void* u) {
        auto* p = static_cast<Probe*>(u);
        ++p->destroyed;
        if (std::uncaught_exceptions() > 0) ++p->destroyed_while_unwinding;
    };
    auto run = [&](uint32_t func_id, bool observe_sub, const char* what) {
        Probe probe;
        KilnGameFuncSubDesc vd{};
        vd.size = sizeof(vd);
        vd.func_id = observe_sub ? func_id : 0x00990212u;
        vd.phase = observe_sub ? KILN_GF_PHASE_OBSERVE : KILN_GF_PHASE_BEFORE;
        vd.destroy_user = destroy;
        FakeCtx fc{api, 0};
        check(api->subscribe(1, &vd, [](KilnGameFuncCall*, void*) {}, &probe, &fc.victim) == KILN_OK,
              std::string("ebr-unwind: victim sub for ") + what);
        KilnHandle fh = 0;
        check(api->set_fake(func_id, [](KilnCallFrame*, void* u) -> KilnResult {
            auto* x = static_cast<FakeCtx*>(u);
            (void)x->api->unsubscribe(x->victim);
            throw UwEx{};
        }, &fc, &fh) == KILN_OK, std::string("ebr-unwind: throwing fake for ") + what);
        KilnCallFrame f{};
        bool caught = false;
        try {
            (void)api->invoke_hook_for_test(func_id, &f, 0);
        } catch (const UwEx&) {
            caught = true;
        }
        check(caught && probe.destroyed_while_unwinding == 0,
              std::string("ebr-unwind: ") + what + ": destroy_user never ran inside the unwind");
        api->clear_fake(fh);
        KilnGameFuncSubDesc dd{};
        dd.size = sizeof(dd);
        dd.func_id = 0x00990212u;
        dd.phase = KILN_GF_PHASE_BEFORE;
        KilnHandle hd = 0;
        if (api->subscribe(2, &dd, [](KilnGameFuncCall*, void*) {}, nullptr, &hd) == KILN_OK) api->unsubscribe(hd);
        check(probe.destroyed == 1, std::string("ebr-unwind: ") + what + ": reclaimed once the unwind is over");
    };
    run(0x00990210u, true, "ObserveOnly");
    run(0x00990211u, false, "Empty");
    for (KilnOwner o : {1u, 2u}) api->revoke_owner(o);
}

// ---- Test 24d: AfterOnly / BeforeAfterOnly plans: a throwing original still runs every AFTER, flagged UNWINDING -----
// Both fast paths have their own guard (AfterGuard / BaAfterGuard); the General-plan unwind tests (11, 16d) carry an
// OBSERVE, so they never reach these paths.
void test_unwind_after_only_and_before_after_only() {
    static const FuncDesc kUaFuncs[] = {
        {"ua.after", "Ua After", "ua/After", "", 0x00990220u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER, 1u, 0u, KILN_SIG_U64,
         8u, false, nullptr, 0u},
        {"ua.both", "Ua Both", "ua/Both", "", 0x00990221u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER, 1u, 0u, KILN_SIG_U64,
         8u, false, nullptr, 0u},
        {"ua.other", "Ua Other", "ua/Other", "", 0x00990222u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_BEFORE, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
    };
    MockHost host;
    host.symbols["ua/After"] = host.image_base + 0x132000;
    host.symbols["ua/Both"] = host.image_base + 0x132100;
    host.symbols["ua/Other"] = host.image_base + 0x132200;
    GameFunctionsCore core(host.make_env(true), kUaFuncs, 3);
    const KilnGateFunctionsApi* api = core.table();
    if (!api) return;

    struct UaEx {
        int code = 0;
    };
    struct Probe {
        int destroyed = 0;
        int destroyed_while_unwinding = 0;
    };
    std::vector<std::string> log;
    struct Tag {
        std::vector<std::string>* log;
        const char* tag;
        const KilnGateFunctionsApi* api;
        KilnHandle* victim;  // unsubscribed (a plan retired) by this AFTER, once
    };
    auto log_cb = [](KilnGameFuncCall* c, void* u) {
        auto* t = static_cast<Tag*>(u);
        std::string e = t->tag;
        if (c->flags & KILN_GF_CALL_UNWINDING) e += "u";
        t->log->push_back(e);
        if (t->victim && *t->victim) {
            (void)t->api->unsubscribe(*t->victim);
            *t->victim = 0;
        }
    };
    std::vector<std::unique_ptr<Tag>> tags;
    auto sub = [&](uint32_t func_id, uint32_t phase, int32_t prio, const char* tag, KilnHandle* victim = nullptr) {
        tags.push_back(std::make_unique<Tag>(Tag{&log, tag, api, victim}));
        KilnGameFuncSubDesc d{};
        d.size = sizeof(d);
        d.func_id = func_id;
        d.phase = phase;
        d.priority = prio;
        KilnHandle h = 0;
        check(api->subscribe(1, &d, log_cb, tags.back().get(), &h) == KILN_OK, std::string("ua: sub ") + tag);
    };
    struct Orig {
        std::vector<std::string>* log;
        bool do_throw = false;
    } orig{&log};
    auto fake = [](KilnCallFrame* f, void* u) -> KilnResult {
        auto* o = static_cast<Orig*>(u);
        o->log->push_back(o->do_throw ? "ORIG_THROW" : "ORIG");
        if (o->do_throw) throw UaEx{24};
        f->rax = 1;
        return KILN_OK;
    };
    auto destroy = [](void* u) {
        auto* p = static_cast<Probe*>(u);
        ++p->destroyed;
        if (std::uncaught_exceptions() > 0) ++p->destroyed_while_unwinding;
    };

    auto run = [&](uint32_t func_id, bool with_before, const char* what) {
        log.clear();
        tags.clear();
        Probe probe;
        KilnGameFuncSubDesc vd{};
        vd.size = sizeof(vd);
        vd.func_id = 0x00990222u;
        vd.phase = KILN_GF_PHASE_BEFORE;
        vd.destroy_user = destroy;
        KilnHandle victim = 0;
        check(api->subscribe(2, &vd, [](KilnGameFuncCall*, void*) {}, &probe, &victim) == KILN_OK,
              std::string("ua: victim sub for ") + what);
        if (with_before) {
            sub(func_id, KILN_GF_PHASE_BEFORE, 110, "B110");
            sub(func_id, KILN_GF_PHASE_BEFORE, 10, "B10");
        }
        // AFTER runs priority ASC, then seq DESC (LIFO): A10 -> A50b -> A50a.
        sub(func_id, KILN_GF_PHASE_AFTER, 50, "A50a");
        sub(func_id, KILN_GF_PHASE_AFTER, 10, "A10", &victim);
        sub(func_id, KILN_GF_PHASE_AFTER, 50, "A50b");
        KilnHandle fh = 0;
        check(api->set_fake(func_id, fake, &orig, &fh) == KILN_OK, std::string("ua: set_fake for ") + what);

        orig.do_throw = true;
        KilnCallFrame f{};
        int caught = 0;
        try {
            (void)api->invoke_hook_for_test(func_id, &f, 0);
        } catch (const UaEx& ex) {
            caught = ex.code;
        }
        std::vector<std::string> want_unwind;
        if (with_before) want_unwind = {"B110", "B10"};
        for (const char* e : {"ORIG_THROW", "A10u", "A50bu", "A50au"}) want_unwind.push_back(e);
        check(caught == 24, std::string("ua: ") + what + ": the original's exception reaches the caller");
        check(log == want_unwind,
              std::string("ua: ") + what + ": a throwing original runs every AFTER once, LIFO, flagged UNWINDING");
        check(probe.destroyed_while_unwinding == 0,
              std::string("ua: ") + what + ": a plan an AFTER retires during the unwind is not reclaimed inside it");

        log.clear();
        orig.do_throw = false;
        check(api->invoke_hook_for_test(func_id, &f, 0) == KILN_OK, std::string("ua: ") + what + ": plain call");
        std::vector<std::string> want_plain;
        if (with_before) want_plain = {"B110", "B10"};
        for (const char* e : {"ORIG", "A10", "A50b", "A50a"}) want_plain.push_back(e);
        check(log == want_plain, std::string("ua: ") + what + ": UNWINDING does not leak into the next call");
        KilnGameFuncSubDesc dd{};
        dd.size = sizeof(dd);
        dd.func_id = 0x00990222u;
        dd.phase = KILN_GF_PHASE_BEFORE;
        KilnHandle hd = 0;
        if (api->subscribe(3, &dd, [](KilnGameFuncCall*, void*) {}, nullptr, &hd) == KILN_OK) api->unsubscribe(hd);
        check(victim == 0 && probe.destroyed == 1,
              std::string("ua: ") + what + ": the retired plan is reclaimed once the unwind is over");
        api->clear_fake(fh);
        for (KilnOwner o : {1u, 2u, 3u}) api->revoke_owner(o);
    };
    run(0x00990220u, false, "AfterOnly");
    run(0x00990221u, true, "BeforeAfterOnly");
}

// ---- Test 25: address(), tap_address(), prepare_call(), note_call_fault() -------------------------------------------
void test_address_prepare_call_and_note_fault() {
    static const TapDesc kPrepTaps[] = {
        {"pTap", "prep/Tap", "prep.cap", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RAX, 0ull},
        {"pMiss", "prep/MissTap", "", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RAX, 0ull},
    };
    static const FuncDesc kPrepFuncs[] = {
        {"prep.ok", "Prep Ok", "prep/Ok", "prep.cap", 0x00990300u, KILN_GF_SIDE_SERVER, KILN_GF_THREAD_SERVER_TICK,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER, 2u, 0u,
         KILN_SIG_U64, 8u, false, kPrepTaps, 2u},
        {"prep.noCall", "Prep NoCall", "prep/NoCall", "", 0x00990301u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_ADVANCED, KILN_GF_MODE_BEFORE, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
        {"prep.client", "Prep Client", "prep/Client", "", 0x00990302u, KILN_GF_SIDE_CLIENT, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_ADVANCED, KILN_GF_MODE_CALL, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
        {"prep.unres", "Prep Unres", "prep/Unres", "", 0x00990303u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_ADVANCED, KILN_GF_MODE_CALL, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
    };
    MockHost host;
    host.side = KILN_SIDE_SERVER;
    const uintptr_t kOkAddr = host.image_base + 0x140000;
    const uintptr_t kTapAddr = host.image_base + 0x140040;
    host.symbols["prep/Ok"] = kOkAddr;
    host.symbols["prep/Tap"] = kTapAddr;
    host.symbols["prep/NoCall"] = host.image_base + 0x140100;
    host.symbols["prep/Client"] = host.image_base + 0x140200;
    host.revoked_owners.insert(99);
    host.advanced_mod_owners.insert(50);

    struct FaultLog {
        int calls = 0;
        uintptr_t last_target = 0;
        unsigned long last_code = 0;
    };
    static FaultLog fl;
    fl = {};
    GameFunctionsEnv env = host.make_env(true);
    env.log_call_fault = [](void*, uintptr_t target, unsigned long code) {
        ++fl.calls;
        fl.last_target = target;
        fl.last_code = code;
    };

    GameFunctionsCore core(env, kPrepFuncs, 4);
    const KilnGateFunctionsApi* api = core.table();

    // address() / tap_address()
    check(api->address(0x00990300u) == kOkAddr && api->tap_address(0x00990300u, 0) == kTapAddr,
          "address: resolved function and tap return live addresses");
    check(api->tap_address(0x00990300u, 1) == 0 && api->tap_address(0x00990300u, 9) == 0,
          "tap_address: unresolved and out-of-range taps return 0");
    check(api->address(0x00990302u) == 0 && api->address(0x00990303u) == 0 && api->address(0xDEADu) == 0,
          "address: wrong side, unresolved, and unknown return 0");
    host.features["prep.cap"] = false;
    check(api->address(0x00990300u) == 0 && api->tap_address(0x00990300u, 0) == 0,
          "address: disabled capability returns 0");
    host.features["prep.cap"] = true;

    // prepare_call() validations
    uintptr_t tgt = 123;
    check(api->prepare_call(0, 0x00990300u, 0, 0, nullptr) == KILN_ERR_INVALID_ARGUMENT, "prepare_call: null out");
    check(api->prepare_call(0, 0x00990300u, 0, 0x80u, &tgt) == KILN_ERR_INVALID_ARGUMENT, "prepare_call: bad flags");
    check(api->prepare_call(0, 0x00990300u, 0, KILN_GF_CALL_EX_BYPASS_ALL | KILN_GF_CALL_EX_DOWNSTREAM, &tgt) ==
              KILN_ERR_INVALID_ARGUMENT,
          "prepare_call: conflicting flags");
    check(api->prepare_call(99, 0x00990300u, 0, 0, &tgt) == KILN_ERR_REVOKED, "prepare_call: revoked owner");
    check(api->prepare_call(0, 0xDEADu, 0, 0, &tgt) == KILN_ERR_NOT_FOUND, "prepare_call: unknown id");
    check(api->prepare_call(0, 0x00990301u, 0, 0, &tgt) == KILN_GF_ERR_MODE_DENIED, "prepare_call: no CALL mode");
    check(api->prepare_call(0, 0x00990302u, 0, 0, &tgt) == KILN_GF_ERR_WRONG_SIDE, "prepare_call: wrong side");
    check(api->prepare_call(50, 0x00990300u, 0, 0, &tgt) == KILN_OK && tgt == kOkAddr,
          "prepare_call: mod allowed on SERVICE function");
    host.threads[KILN_GF_THREAD_SERVER_TICK] = false;
    check(api->prepare_call(0, 0x00990300u, 0, 0, &tgt) == KILN_ERR_WRONG_THREAD, "prepare_call: wrong thread");
    host.threads[KILN_GF_THREAD_SERVER_TICK] = true;
    check(api->prepare_call(0, 0x00990303u, 0, 0, &tgt) == KILN_ERR_UNAVAILABLE, "prepare_call: unresolved");
    host.features["prep.cap"] = false;
    check(api->prepare_call(0, 0x00990300u, 0, 0, &tgt) == KILN_ERR_UNAVAILABLE, "prepare_call: cap disabled");
    host.features["prep.cap"] = true;

    // Normal call, BYPASS_ALL unhooked, DOWNSTREAM unhooked
    check(api->prepare_call(0, 0x00990300u, 0, 0, &tgt) == KILN_OK && tgt == kOkAddr, "prepare_call: normal ok");
    check(api->prepare_call(0, 0x00990300u, 0, KILN_GF_CALL_EX_BYPASS_ALL, &tgt) == KILN_OK && tgt == kOkAddr,
          "prepare_call: unhooked BYPASS_ALL returns target");
    check(api->prepare_call(0, 0x00990300u, 0, KILN_GF_CALL_EX_DOWNSTREAM, &tgt) == KILN_OK && tgt == kOkAddr,
          "prepare_call: unhooked DOWNSTREAM returns target");

    // Fake active -> KILN_GF_ERR_USE_SLOW_CALL (204)
    KilnHandle fh = 0;
    check(api->set_fake(0x00990300u, [](KilnCallFrame*, void*) -> KilnResult { return KILN_OK; }, nullptr, &fh) == KILN_OK,
          "prepare_call: set_fake");
    check(api->prepare_call(0, 0x00990300u, 0, 0, &tgt) == KILN_GF_ERR_USE_SLOW_CALL && tgt == 0,
          "prepare_call: active fake returns KILN_GF_ERR_USE_SLOW_CALL");
    check(api->clear_fake(fh) == KILN_OK, "prepare_call: clear_fake");

    // Hooked with subscriber at priority 10
    KilnGameFuncSubDesc d{};
    d.size = sizeof(d);
    d.func_id = 0x00990300u;
    d.phase = KILN_GF_PHASE_BEFORE;
    d.priority = 10;
    KilnHandle hsub = 0;
    check(api->subscribe(1, &d, [](KilnGameFuncCall*, void*) {}, nullptr, &hsub) == KILN_OK, "prepare_call: sub");
    const uintptr_t kCont = kOkAddr + 0x10000000ull;  // MockHost entry_continuation formula
    check(api->prepare_call(0, 0x00990300u, 0, KILN_GF_CALL_EX_BYPASS_ALL, &tgt) == KILN_OK && tgt == kCont,
          "prepare_call: hooked BYPASS_ALL returns continuation");
    check(api->prepare_call(0, 0x00990300u, 20, KILN_GF_CALL_EX_DOWNSTREAM, &tgt) == KILN_GF_ERR_USE_SLOW_CALL &&
              tgt == 0,
          "prepare_call: DOWNSTREAM with live downstream sub (10 < 20) returns KILN_GF_ERR_USE_SLOW_CALL");
    check(api->prepare_call(0, 0x00990300u, 10, KILN_GF_CALL_EX_DOWNSTREAM, &tgt) == KILN_OK && tgt == kCont,
          "prepare_call: DOWNSTREAM with 0 downstream subs (10 is not < 10) returns continuation");

    // note_call_fault() increments fault_count and invokes log_call_fault
    api->note_call_fault(0x00990300u, kOkAddr, 0xC0000005ul);
    check(fl.calls == 1 && fl.last_target == kOkAddr && fl.last_code == 0xC0000005ul,
          "note_call_fault: invokes env.log_call_fault with target and code");
    const auto rep = nlohmann::json::parse(core.report_json_string());
    check(rep["counts"]["calls"].get<uint64_t>() == 6 && rep["counts"]["faults"].get<uint64_t>() == 1,
          "prepare_call + note_call_fault: report_json reflects 6 calls and 1 fault");

    // Other links behind the continuation: a direct call of it cannot set caller 0 for them (call_ex's CallerScope),
    // so prepare_call sends the caller to the slow path; call_ex itself still calls the continuation.
    host.continuation_links = true;
    check(api->prepare_call(0, 0x00990300u, 0, KILN_GF_CALL_EX_BYPASS_ALL, &tgt) == KILN_GF_ERR_USE_SLOW_CALL && tgt == 0,
          "prepare_call: BYPASS_ALL with links behind the continuation returns KILN_GF_ERR_USE_SLOW_CALL");
    check(api->prepare_call(0, 0x00990300u, 10, KILN_GF_CALL_EX_DOWNSTREAM, &tgt) == KILN_GF_ERR_USE_SLOW_CALL &&
              tgt == 0,
          "prepare_call: empty DOWNSTREAM with links behind the continuation returns KILN_GF_ERR_USE_SLOW_CALL");
    check(api->prepare_call(0, 0x00990300u, 0, 0, &tgt) == KILN_OK && tgt == kOkAddr,
          "prepare_call: a plain call (the entry, through every link) is unaffected");
    KilnCallFrame cf{};
    host.caller_exchanges.clear();
    check(api->call_ex(0, 0x00990300u, &cf, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_OK && host.last_call_target == kCont &&
              host.caller_exchanges.size() == 2 && host.caller_exchanges[0].second == 0,
          "call_ex: the slow path calls the continuation with caller 0 set around it");
    host.continuation_links = false;

    // address() follows state(): a hooked function keeps its address while its capability is off.
    host.features["prep.cap"] = false;
    check(api->state(0x00990300u) == KILN_GF_STATE_HOOKED && api->address(0x00990300u) == kOkAddr,
          "address: hooked + capability off returns the address, as state() == HOOKED and address_of() do");
    check(api->tap_address(0x00990300u, 0) == 0 && api->tap_state(0x00990300u, 0) == KILN_GF_STATE_UNAVAILABLE,
          "tap_address: an unhooked tap with its capability off still returns 0 (state UNAVAILABLE)");
    host.features["prep.cap"] = true;
    api->unsubscribe(hsub);

    // A throwing env.resolve_symbol (first call after a resolution change) is "unavailable", never an exception.
    host.throw_on_resolve = true;
    host.symbols["prep/Unres"] = host.image_base + 0x140300;
    bool threw = false;
    KilnResult rc_call = KILN_OK, rc_bypass = KILN_OK;
    try {
        KilnCallFrame tf{};
        rc_call = api->call(0, 0x00990303u, &tf);
        rc_bypass = api->call_ex(0, 0x00990303u, &tf, 0, KILN_GF_CALL_EX_BYPASS_ALL);
    } catch (...) {
        threw = true;
    }
    check(!threw && rc_call == KILN_ERR_UNAVAILABLE && rc_bypass == KILN_ERR_UNAVAILABLE,
          "call / call_ex(BYPASS_ALL): a throwing resolve_symbol returns KILN_ERR_UNAVAILABLE and throws nothing");
    host.throw_on_resolve = false;
    KilnCallFrame tf2{};
    check(api->call(0, 0x00990303u, &tf2) == KILN_OK && host.last_call_target == host.image_base + 0x140300,
          "call: resolves on the next call once the host stops throwing");
}

// ---- Test 26: KILN_GF_SUB_TYPED_ISOLATED + BeforeOnly CONTINUE fast path --------------------------------------------
void test_tap_typed_isolated_and_before_only_fast_path() {
    static const TapDesc kIsoTaps[] = {
        {"isoTap", "iso/Tap", "", KILN_GF_TAP_MODIFY, false, KILN_GF_REG_RAX | KILN_GF_REG_RBX, KILN_GF_REG_RAX},
    };
    static const FuncDesc kIsoFuncs[] = {
        {"iso.fn", "Iso Fn", "iso/Fn", "", 0x00990400u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_ADVANCED,
         KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER | KILN_GF_MODE_CANCEL,
         2u, 0u, KILN_SIG_U64, 8u, false, kIsoTaps, 1u},
    };
    MockHost host;
    host.symbols["iso/Fn"] = host.image_base + 0x150000;
    host.symbols["iso/Tap"] = host.image_base + 0x150040;
    host.advanced_mod_owners.insert(30);
    static std::set<KilnOwner> ext_owners;
    ext_owners = {40};  // external owner pretending to be non-adv-mod

    GameFunctionsEnv env = host.make_env(true);
    env.owner_may_alias = [](void*, KilnOwner o) { return ext_owners.count(o) == 0; };
    GameFunctionsCore core(env, kIsoFuncs, 1);
    const KilnGateFunctionsApi* api = core.table();

    // Entry subscribe rejects KILN_GF_SUB_TYPED_ISOLATED (tap-only flag)
    KilnGameFuncSubDesc bad_sd{};
    bad_sd.size = sizeof(bad_sd);
    bad_sd.func_id = 0x00990400u;
    bad_sd.phase = KILN_GF_PHASE_BEFORE;
    bad_sd.flags = KILN_GF_SUB_TYPED_ISOLATED;
    KilnHandle hbad = 0;
    check(api->subscribe(1, &bad_sd, [](KilnGameFuncCall*, void*) {}, nullptr, &hbad) == KILN_ERR_INVALID_ARGUMENT,
          "typed-isolated: rejected on entry subscribe()");

    // Tap subscribe with KILN_GF_SUB_TYPED_ISOLATED:
    //  - trusted internal owner 1 -> receives &regs directly (same pointer!)
    //  - external advanced mod 30 -> silently ignored, receives shadow copy & write_mask enforced
    //  - untrusted external owner 40 (owner_may_alias == false) -> silently ignored, shadow copy & write_mask enforced
    struct TapProbe {
        const KilnRegisters* expected_ptr = nullptr;
        bool saw_direct_ptr = false;
        bool try_write_rbx = false;
    } p_trusted, p_adv, p_ext;

    auto tap_cb = [](KilnRegisters* r, uintptr_t, void* u) {
        auto* p = static_cast<TapProbe*>(u);
        p->saw_direct_ptr = (r == p->expected_ptr);
        if (p->try_write_rbx) {
            r->rax += 1;
            r->rbx = 0xBADBAD;  // NOT in write_mask!
        }
    };
    KilnGameFuncTapDesc td{};
    td.size = sizeof(td);
    td.func_id = 0x00990400u;
    td.tap_index = 0;
    td.mode = KILN_GF_TAP_MODIFY;
    td.flags = KILN_GF_SUB_TYPED_ISOLATED;
    KilnGameFuncTapDesc td_adv = td;
    td_adv.flags = KILN_GF_SUB_TYPED_ISOLATED | KILN_GF_SUB_ADVANCED_MOD;
    KilnHandle ht1 = 0, ht30 = 0, ht40 = 0;
    p_adv.try_write_rbx = true;
    p_ext.try_write_rbx = true;
    check(api->subscribe_tap(1, &td, tap_cb, &p_trusted, &ht1) == KILN_OK &&
              api->subscribe_tap(30, &td_adv, tap_cb, &p_adv, &ht30) == KILN_OK &&
              api->subscribe_tap(40, &td, tap_cb, &p_ext, &ht40) == KILN_OK,
          "typed-isolated: all three tap subscriptions accepted");

    KilnRegisters regs{};
    regs.rax = 10;
    regs.rbx = 0x1234;
    p_trusted.expected_ptr = p_adv.expected_ptr = p_ext.expected_ptr = &regs;
    check(api->trigger_tap_for_test(0x00990400u, 0, &regs, 0) == KILN_OK, "typed-isolated: trigger tap");
    check(p_trusted.saw_direct_ptr, "typed-isolated: trusted internal owner receives direct regs pointer (no 408B copy)");
    check(!p_adv.saw_direct_ptr && !p_ext.saw_direct_ptr,
          "typed-isolated: advanced mod and non-aliasable owner silently fall back to shadow copy");
    check(regs.rax == 12 && regs.rbx == 0x1234,
          "typed-isolated: write_mask still discards forbidden rbx writes from untrusted subscribers");
    for (KilnHandle h : {ht1, ht30, ht40}) api->unsubscribe(h);

    // BeforeOnly fast path: entry_trampoline returns KILN_TYPED_CONTINUE without calling call_original_frame!
    bool do_cancel = false;
    KilnGameFuncSubDesc sd{};
    sd.size = sizeof(sd);
    sd.func_id = 0x00990400u;
    sd.phase = KILN_GF_PHASE_BEFORE;
    KilnHandle hb = 0;
    check(api->subscribe(1, &sd, [](KilnGameFuncCall* c, void* u) {
        c->frame->gpr[0] += 5;
        if (*static_cast<bool*>(u)) c->flags |= KILN_GF_CALL_CANCELLED;
    }, &do_cancel, &hb) == KILN_OK, "before-only: sub BEFORE");

    auto [tramp, tuser] = host.installed_entry_trampolines[0];
    const int orig_before = host.orig_frame_calls;
    KilnCallFrame f{};
    f.gpr[0] = 10;
    check(tramp(&f, tuser) == KILN_TYPED_CONTINUE && f.gpr[0] == 15 && host.orig_frame_calls == orig_before,
          "before-only: uncancelled entry_trampoline mutates args and returns KILN_TYPED_CONTINUE (no call_original_frame)");

    do_cancel = true;
    f.gpr[0] = 10;
    check(tramp(&f, tuser) == KILN_TYPED_SKIP && host.orig_frame_calls == orig_before,
          "before-only: cancelled entry_trampoline returns KILN_TYPED_SKIP");

    // Adding an AFTER switches to BeforeAfterOnly -> dispatches original and returns KILN_TYPED_SKIP
    do_cancel = false;
    sd.phase = KILN_GF_PHASE_AFTER;
    KilnHandle ha = 0;
    check(api->subscribe(1, &sd, [](KilnGameFuncCall* c, void*) { c->frame->rax += 1; }, nullptr, &ha) == KILN_OK,
          "before-only: add AFTER");
    host.orig_frame_ret = 100;
    f.gpr[0] = 10;
    check(tramp(&f, tuser) == KILN_TYPED_SKIP && host.orig_frame_calls == orig_before + 1 && f.rax == 101,
          "before-after: entry_trampoline runs original + AFTER and returns KILN_TYPED_SKIP");
    api->unsubscribe(hb);
    api->unsubscribe(ha);
}

// ---- Test 25b: prepare_call lets a host throw reach the service guard (never std::terminate) ------------------------
// The generated direct path calls prepare_call instead of call_ex, so it must keep call_ex's guard semantics: the
// service's GF_GUARD turns a throw from Kiln's own checks into KILN_ERR_INTERNAL. That only works if the core's
// prepare_call is not noexcept (a throw through a noexcept frame is std::terminate before any guard sees it).
void test_prepare_call_guard_contract() {
    static_assert(!noexcept(std::declval<GameFunctionsCore&>().prepare_call(KilnOwner{}, 0u, 0, 0u,
                                                                             static_cast<uintptr_t*>(nullptr))),
                  "prepare_call must stay throwing so t_prepare_call's GF_GUARD can catch (no std::terminate)");
    static const FuncDesc kGuardFuncs[] = {
        {"guard.ok", "Guard Ok", "guard/Ok", "", 0x00990700u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_SERVER_TICK,
         KILN_GF_STABILITY_ADVANCED, KILN_GF_MODE_CALL, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
    };
    static std::atomic<bool> throw_thread{false};
    throw_thread = false;
    MockHost host;
    host.symbols["guard/Ok"] = host.image_base + 0x150000;
    GameFunctionsEnv env = host.make_env(true);
    env.on_thread = [](void*, uint32_t) -> bool {
        if (throw_thread.load()) throw std::runtime_error("on_thread");
        return true;
    };
    GameFunctionsCore core(env, kGuardFuncs, 1);

    uintptr_t tgt = 123;
    check(core.prepare_call(0, 0x00990700u, 0, 0, &tgt) == KILN_OK && tgt == host.image_base + 0x150000,
          "prepare-guard: ok before the host throws");
    throw_thread = true;
    tgt = 123;
    bool threw = false;
    try {
        (void)core.prepare_call(0, 0x00990700u, 0, 0, &tgt);
    } catch (const std::runtime_error&) {
        threw = true;
    }
    check(threw && tgt == 0, "prepare-guard: a host throw leaves prepare_call (out cleared), for GF_GUARD to catch");
    throw_thread = false;
    check(core.prepare_call(0, 0x00990700u, 0, 0, &tgt) == KILN_OK && tgt == host.image_base + 0x150000,
          "prepare-guard: ok again once the host stops throwing");
}

// ---- Test 27: Asymmetric EBR multi-thread hammer test (8 readers vs 2 writers, ASan + TSan clean) ------------------
void test_asymmetric_ebr_mt_hammer() {
    static const TapDesc kHammerTaps[] = {
        {"hTap", "hammer/Tap", "", KILN_GF_TAP_MODIFY, false, KILN_GF_REG_RAX, KILN_GF_REG_RAX},
    };
    static const FuncDesc kHammerFuncs[] = {
        {"hammer.fn", "Hammer Fn", "hammer/Fn", "", 0x00990500u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE,
         KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_CANCEL,
         2u, 0u, KILN_SIG_U64, 8u, false, kHammerTaps, 1u},
    };
    MockHost host;
    host.symbols["hammer/Fn"] = host.image_base + 0x160000;
    host.symbols["hammer/Tap"] = host.image_base + 0x160040;
    GameFunctionsEnv env = host.make_env(true);
    env.call_original_frame = [](void*, KilnCallFrame* f) -> KilnResult {
        f->rax = f->gpr[0] + f->gpr[1];
        return KILN_OK;
    };
    env.call_with_frame = [](void*, uintptr_t, KilnCallFrame* f, uint32_t) -> bool {
        f->rax = f->gpr[0] + f->gpr[1];
        return true;
    };
    GameFunctionsCore core(env, kHammerFuncs, 1);
    const KilnGateFunctionsApi* api = core.table();

    // Install entry and tap links up front so trampolines are live before threads spawn.
    KilnGameFuncSubDesc init_sd{};
    init_sd.size = sizeof(init_sd);
    init_sd.func_id = 0x00990500u;
    init_sd.phase = KILN_GF_PHASE_BEFORE;
    KilnHandle h_init_e = 0;
    check(api->subscribe(1, &init_sd, [](KilnGameFuncCall*, void*) {}, nullptr, &h_init_e) == KILN_OK,
          "ebr-hammer: prime entry hook");
    KilnGameFuncTapDesc init_td{};
    init_td.size = sizeof(init_td);
    init_td.func_id = 0x00990500u;
    init_td.tap_index = 0;
    init_td.mode = KILN_GF_TAP_OBSERVE;
    KilnHandle h_init_t = 0;
    check(api->subscribe_tap(1, &init_td, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &h_init_t) == KILN_OK,
          "ebr-hammer: prime tap hook");
    api->unsubscribe(h_init_e);
    api->unsubscribe(h_init_t);

    auto [e_tramp, e_user] = host.installed_entry_trampolines[0];
    auto [t_tramp, t_user] = host.installed_tap_trampolines[{0u, 0u}];

    constexpr uint64_t kAliveMagic = 0x5A5A1234DEADBEEFull;
    constexpr uint64_t kDeadMagic = 0xDEAD0000DEAD0000ull;
    struct UserBox {
        std::atomic<uint64_t> magic{kAliveMagic};
        std::atomic<int>* destroyed = nullptr;
        std::atomic<int>* bad_magic = nullptr;
    };

    std::atomic<int> allocated{0};
    std::atomic<int> destroyed{0};
    std::atomic<int> bad_magic{0};
    std::atomic<bool> stop{false};

    auto destroy_box = [](void* u) {
        auto* b = static_cast<UserBox*>(u);
        b->magic.store(kDeadMagic, std::memory_order_relaxed);
        b->destroyed->fetch_add(1, std::memory_order_relaxed);
        delete b;
    };
    auto sub_cb = [](KilnGameFuncCall* c, void* u) {
        auto* b = static_cast<UserBox*>(u);
        if (b->magic.load(std::memory_order_relaxed) != kAliveMagic) {
            b->bad_magic->fetch_add(1, std::memory_order_relaxed);
        }
        c->frame->gpr[0] += 1;
    };
    auto tap_cb = [](KilnRegisters* r, uintptr_t, void* u) {
        auto* b = static_cast<UserBox*>(u);
        if (b->magic.load(std::memory_order_relaxed) != kAliveMagic) {
            b->bad_magic->fetch_add(1, std::memory_order_relaxed);
        }
        r->rax += 1;
    };

    std::vector<std::thread> readers;
    for (int t = 0; t < 8; ++t) {
        readers.emplace_back([&, t]() {
            KilnCallFrame cf{};
            KilnRegisters regs{};
            uintptr_t tgt = 0;
            uint64_t iters = 0;
            while (!stop.load(std::memory_order_relaxed) || iters < 2000) {
                cf.gpr[0] = static_cast<uint64_t>(t);
                cf.gpr[1] = iters;
                (void)e_tramp(&cf, e_user);
                regs.rax = iters;
                t_tramp(&regs, t_user);
                if ((iters & 7u) == 0) {
                    (void)api->call(0, 0x00990500u, &cf);
                    (void)api->prepare_call(0, 0x00990500u, 0, 0, &tgt);
                    (void)api->state(0x00990500u);
                }
                ++iters;
            }
        });
    }

    std::vector<std::thread> writers;
    for (int w = 0; w < 2; ++w) {
        writers.emplace_back([&, w]() {
            const KilnOwner own = static_cast<KilnOwner>(10 + w);
            for (int iter = 0; iter < 400; ++iter) {
                auto* b1 = new UserBox{};
                b1->destroyed = &destroyed;
                b1->bad_magic = &bad_magic;
                allocated.fetch_add(1, std::memory_order_relaxed);
                KilnGameFuncSubDesc sd{};
                sd.size = sizeof(sd);
                sd.func_id = 0x00990500u;
                sd.phase = (iter % 3 == 0) ? KILN_GF_PHASE_BEFORE
                           : (iter % 3 == 1) ? KILN_GF_PHASE_AFTER
                                             : KILN_GF_PHASE_OBSERVE;
                sd.priority = (iter % 5) * 10;
                sd.destroy_user = destroy_box;
                KilnHandle hs = 0;
                if (api->subscribe(own, &sd, sub_cb, b1, &hs) != KILN_OK) delete b1;

                auto* b2 = new UserBox{};
                b2->destroyed = &destroyed;
                b2->bad_magic = &bad_magic;
                allocated.fetch_add(1, std::memory_order_relaxed);
                KilnGameFuncTapDesc td{};
                td.size = sizeof(td);
                td.func_id = 0x00990500u;
                td.tap_index = 0;
                td.mode = (iter & 1) ? KILN_GF_TAP_MODIFY : KILN_GF_TAP_OBSERVE;
                td.flags = (iter & 2) ? KILN_GF_SUB_TYPED_ISOLATED : 0u;
                td.destroy_user = destroy_box;
                KilnHandle ht = 0;
                if (api->subscribe_tap(own, &td, tap_cb, b2, &ht) != KILN_OK) delete b2;

                KilnHandle hf = 0;
                if (w == 0 && (iter % 7 == 0)) {
                    (void)api->set_fake(
                        0x00990500u,
                        [](KilnCallFrame* f, void*) -> KilnResult {
                            f->rax = 42;
                            return KILN_OK;
                        },
                        nullptr, &hf);
                }
                if (hs) (void)api->unsubscribe(hs);
                if (ht) (void)api->unsubscribe(ht);
                if (hf) (void)api->clear_fake(hf);
            }
        });
    }

    for (auto& w : writers) w.join();
    stop.store(true, std::memory_order_relaxed);
    for (auto& r : readers) r.join();

    // One final quiet subscribe/unsubscribe drains any tail EBR objects now that all readers exited.
    KilnHandle h_drain = 0;
    if (api->subscribe(1, &init_sd, [](KilnGameFuncCall*, void*) {}, nullptr, &h_drain) == KILN_OK) {
        api->unsubscribe(h_drain);
    }
    check(bad_magic.load() == 0 && destroyed.load() == allocated.load() && allocated.load() == 1600,
          "ebr-hammer: 8 readers + 2 writers completed with zero UAF and exact destroy_user reclamation");
}

// ---- Test 28: Additive tail ABI prefix compatibility (152/160/176/208/216/248B) + 48/56B descriptors ------------------------
void test_old_table_prefixes_and_descriptor_sizes() {
    static const TapDesc kAbiTaps[] = {
        {"aTap", "abi/Tap", "", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RAX, 0ull},
    };
    static const FuncDesc kAbiFuncs[] = {
        {"abi.fn", "Abi Fn", "abi/Fn", "", 0x00990600u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER, 1u, 0u,
         KILN_SIG_U64, 8u, false, kAbiTaps, 1u},
    };
    MockHost host;
    host.symbols["abi/Fn"] = host.image_base + 0x170000;
    host.symbols["abi/Tap"] = host.image_base + 0x170040;
    GameFunctionsCore core(host.make_env(true), kAbiFuncs, 1);
    const KilnGateFunctionsApi* full = core.table();

    check(sizeof(KilnGateFunctionsApi) == 248 && full->header.size == 248 &&
              offsetof(KilnGateFunctionsApi, call_ex) == 152 && offsetof(KilnGateFunctionsApi, state) == 160 &&
              offsetof(KilnGateFunctionsApi, address) == 176 && offsetof(KilnGateFunctionsApi, tap_address) == 184 &&
              offsetof(KilnGateFunctionsApi, prepare_call) == 192 &&
              offsetof(KilnGateFunctionsApi, note_call_fault) == 200 && offsetof(KilnGateFunctionsApi, wrap) == 208 &&
              offsetof(KilnGateFunctionsApi, wrap_call) == 216 && offsetof(KilnGateFunctionsApi, call_link) == 240,
          "abi-prefix: exact additive v1 tail layout (152/160/176/208/216/248 bytes)");

    // Simulate older 152-byte (pre-call_ex), 160-byte (pre-state), 176-byte (pre-address/prepare_call), 208-byte
    // (pre-wrap) and 216-byte (pre-wrap_call) table views.
    for (uint32_t prefix_sz : {152u, 160u, 176u, 208u, 216u}) {
        KilnGateFunctionsApi view{};
        std::memcpy(&view, full, prefix_sz);
        view.header.size = prefix_sz;
        KilnGameFuncInfo info{};
        info.size = sizeof(info);
        check(view.info(0x00990600u, &info) == KILN_OK && info.state == KILN_GF_STATE_RESOLVED,
              "abi-prefix: info() works on truncated prefix view");
        const bool has_call_ex = view.header.size >= offsetof(KilnGateFunctionsApi, call_ex) + sizeof(view.call_ex);
        const bool has_state = view.header.size >= offsetof(KilnGateFunctionsApi, tap_state) + sizeof(view.tap_state);
        const bool has_prep = view.header.size >= offsetof(KilnGateFunctionsApi, note_call_fault) + sizeof(view.note_call_fault);
        const bool has_wrap = view.header.size >= offsetof(KilnGateFunctionsApi, wrap) + sizeof(view.wrap);
        const bool has_wrap_call = view.header.size >= offsetof(KilnGateFunctionsApi, wrap_call) + sizeof(view.wrap_call);
        check(has_call_ex == (prefix_sz >= 160u) && has_state == (prefix_sz >= 176u) &&
                  has_prep == (prefix_sz >= 208u) && has_wrap == (prefix_sz >= 216u) && !has_wrap_call,
              "abi-prefix: header.size gates call_ex / state / prepare_call / wrap / wrap_call cleanly");
        if (has_call_ex) {
            KilnCallFrame cf{};
            check(view.call_ex(0, 0x00990600u, &cf, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_OK,
                  "abi-prefix: call_ex works on >=160B prefix");
        }
        if (has_state) {
            check(view.state(0x00990600u) == KILN_GF_STATE_RESOLVED &&
                      view.tap_state(0x00990600u, 0) == KILN_GF_STATE_RESOLVED,
                  "abi-prefix: state/tap_state work on 176B prefix");
        }
    }

    // Old 48-byte vs new 56-byte SubDesc and TapDesc both accepted cleanly (and 40-byte rejected).
    check(offsetof(KilnGameFuncSubDesc, on_disabled) == 48 && sizeof(KilnGameFuncSubDesc) == 56 &&
              offsetof(KilnGameFuncTapDesc, on_disabled) == 48 && sizeof(KilnGameFuncTapDesc) == 56,
          "abi-desc: SubDesc and TapDesc are 48B old / 56B current");
    KilnGameFuncSubDesc sd{};
    sd.func_id = 0x00990600u;
    sd.phase = KILN_GF_PHASE_BEFORE;
    sd.on_disabled = [](KilnHandle, void*) {};
    KilnHandle h48 = 0, h56 = 0, hbad = 0;
    sd.size = 40;
    check(full->subscribe(1, &sd, [](KilnGameFuncCall*, void*) {}, nullptr, &hbad) == KILN_ERR_INVALID_ARGUMENT,
          "abi-desc: 40B SubDesc rejected");
    sd.size = 48;
    check(full->subscribe(1, &sd, [](KilnGameFuncCall*, void*) {}, nullptr, &h48) == KILN_OK,
          "abi-desc: 48B SubDesc accepted");
    sd.size = 56;
    check(full->subscribe(1, &sd, [](KilnGameFuncCall*, void*) {}, nullptr, &h56) == KILN_OK,
          "abi-desc: 56B SubDesc accepted");
    full->unsubscribe(h48);
    full->unsubscribe(h56);

    KilnGameFuncTapDesc td{};
    td.func_id = 0x00990600u;
    td.tap_index = 0;
    td.mode = KILN_GF_TAP_OBSERVE;
    td.on_disabled = [](KilnHandle, void*) {};
    KilnHandle ht48 = 0, ht56 = 0, htbad = 0;
    td.size = 40;
    check(full->subscribe_tap(1, &td, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &htbad) ==
              KILN_ERR_INVALID_ARGUMENT,
          "abi-desc: 40B TapDesc rejected");
    td.size = 48;
    check(full->subscribe_tap(1, &td, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &ht48) == KILN_OK,
          "abi-desc: 48B TapDesc accepted");
    td.size = 56;
    check(full->subscribe_tap(1, &td, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &ht56) == KILN_OK,
          "abi-desc: 56B TapDesc accepted");
    full->unsubscribe(ht48);
    full->unsubscribe(ht56);
}

// ---- Test 29: Negative resolve cache (a missing symbol is looked up once per feature_version) -----------------------
// A call() to a function whose symbol sigdb lacks returns UNAVAILABLE without taking mu or looking the symbol up again
// until feature_version moves (sigdb bumps it on every symbol change) or refresh_resolution() runs.
void test_negative_resolve_cache() {
    static const TapDesc kNegTaps[] = {
        {"negTap", "neg/Tap", "", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RAX, 0ull},
    };
    static const FuncDesc kNegFuncs[] = {
        {"test.negFn", "Neg Fn", "neg/Fn", "", 0x00990400u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE, 1u, 0u, KILN_SIG_U64, 8u, false, kNegTaps,
         1u},
    };
    struct NegCtx {
        MockHost host;
        std::atomic<uint64_t> epoch{1};
        std::atomic<int> fn_lookups{0};
        std::atomic<int> tap_lookups{0};
    };
    auto make = [](NegCtx& c, bool versioned) {
        GameFunctionsEnv env = c.host.make_env(true);
        env.ctx = &c;
        env.resolve_symbol = [](void* p, std::string_view name, uintptr_t* out) -> bool {
            auto* x = static_cast<NegCtx*>(p);
            if (name == "neg/Fn") x->fn_lookups.fetch_add(1, std::memory_order_relaxed);
            if (name == "neg/Tap") x->tap_lookups.fetch_add(1, std::memory_order_relaxed);
            std::lock_guard l(x->host.mu);
            auto it = x->host.symbols.find(std::string(name));
            if (it == x->host.symbols.end() || it->second == 0) return false;
            *out = it->second;
            return true;
        };
        if (versioned)
            env.feature_version = [](void* p) -> uint64_t {
                return static_cast<NegCtx*>(p)->epoch.load(std::memory_order_acquire);
            };
        env.call_with_frame = [](void*, uintptr_t, KilnCallFrame* f, uint32_t) -> bool {
            f->rax = 5;
            return true;
        };
        return env;
    };

    NegCtx c;
    GameFunctionsCore core(make(c, true), kNegFuncs, 1);
    const KilnGateFunctionsApi* api = core.table();
    c.fn_lookups.store(0);
    c.tap_lookups.store(0);
    KilnCallFrame frame{};
    for (int i = 0; i < 100; ++i)
        check(api->call(0, 0x00990400u, &frame) == KILN_ERR_UNAVAILABLE, "neg-cache: unresolved call is UNAVAILABLE");
    check(c.fn_lookups.load() == 1, "neg-cache: 100 unresolved calls looked the symbol up ONCE");

    KilnGameFuncTapDesc td{};
    td.size = sizeof(td);
    td.func_id = 0x00990400u;
    td.tap_index = 0;
    td.mode = KILN_GF_TAP_OBSERVE;
    KilnHandle th = 0;
    for (int i = 0; i < 3; ++i)
        check(api->subscribe_tap(1, &td, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &th) == KILN_ERR_UNAVAILABLE,
              "neg-cache: unresolved tap refuses its subscription");
    check(c.tap_lookups.load() == 1, "neg-cache: 3 tap subscribes looked the tap symbol up ONCE");

    // The symbol appears without an epoch bump: the miss stands (sigdb always bumps on a change, so this cannot happen
    // there); the bump retries once and resolves.
    {
        std::lock_guard l(c.host.mu);
        c.host.symbols["neg/Fn"] = c.host.image_base + 0x130000;
        c.host.symbols["neg/Tap"] = c.host.image_base + 0x130040;
    }
    check(api->call(0, 0x00990400u, &frame) == KILN_ERR_UNAVAILABLE && c.fn_lookups.load() == 1,
          "neg-cache: an unchanged epoch keeps the miss");
    c.epoch.fetch_add(1, std::memory_order_release);
    frame = KilnCallFrame{};
    check(api->call(0, 0x00990400u, &frame) == KILN_OK && frame.rax == 5 && c.fn_lookups.load() == 2,
          "neg-cache: an epoch bump retries the lookup and the call runs");
    check(api->address(0x00990400u) == c.host.image_base + 0x130000, "neg-cache: address resolved after the bump");
    check(api->subscribe_tap(1, &td, [](KilnRegisters*, uintptr_t, void*) {}, nullptr, &th) == KILN_OK &&
              c.tap_lookups.load() == 2,
          "neg-cache: the tap resolves after the bump");
    api->unsubscribe(th);

    // refresh_resolution() retries every miss even at an unchanged epoch.
    {
        NegCtx r;
        GameFunctionsCore rcore(make(r, true), kNegFuncs, 1);
        const KilnGateFunctionsApi* rapi = rcore.table();
        check(rapi->call(0, 0x00990400u, &frame) == KILN_ERR_UNAVAILABLE, "neg-cache refresh: unresolved first");
        {
            std::lock_guard l(r.host.mu);
            r.host.symbols["neg/Fn"] = r.host.image_base + 0x140000;
        }
        rcore.refresh_resolution();
        frame = KilnCallFrame{};
        check(rapi->call(0, 0x00990400u, &frame) == KILN_OK && frame.rax == 5,
              "neg-cache refresh: refresh_resolution resolves a cached miss");
    }

    // Without feature_version there is no cache: every unresolved call looks the symbol up (the old behaviour).
    {
        NegCtx u;
        GameFunctionsCore ucore(make(u, false), kNegFuncs, 1);
        const KilnGateFunctionsApi* uapi = ucore.table();
        u.fn_lookups.store(0);
        for (int i = 0; i < 10; ++i) (void)uapi->call(0, 0x00990400u, &frame);
        check(u.fn_lookups.load() == 10, "neg-cache: no feature_version, no negative cache");
    }
}

void test_no_caller_flag_skips_lookup() {
    static const TapDesc kNcTaps[] = {
        {"ncTap", "nc/Tap", "", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RAX, 0ull},
    };
    static const KilnSigArg kNcArgs[] = {
        {{"a", 1}, KILN_SIG_U64, 8u},
        {{"b", 1}, KILN_SIG_U64, 8u},
    };
    static const FuncDesc kNcFuncs[] = {
        {"nc.fn", "Nc Fn", "nc/Fn", "", 0x00990600u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER | KILN_GF_MODE_CANCEL,
         2u, 0u, KILN_SIG_U64, 8u, false, kNcTaps, 1u},
    };
    static const KilnSig kNcSigs[] = {
        {sizeof(KilnSig), 2u, kNcArgs, KILN_SIG_U64, 8u, 0u, {}},
    };

    struct Ctx {
        MockHost host;
        std::atomic<int> caller_lookups{0};
    } c;
    c.host.symbols["nc/Fn"] = c.host.image_base + 0x170000;
    c.host.symbols["nc/Tap"] = c.host.image_base + 0x170040;

    GameFunctionsEnv env = c.host.make_env(true);
    static std::atomic<int>* g_lookups = nullptr;
    g_lookups = &c.caller_lookups;
    env.link_slot = [](void*, KilnHandle link) -> uint32_t { return static_cast<uint32_t>(link & 0xFFFFu); };
    env.caller_at_slot = [](void*, uint32_t slot) -> uintptr_t {
        g_lookups->fetch_add(1, std::memory_order_relaxed);
        return 0x140800000ull + slot;
    };

    GameFunctionsCore core(env, kNcFuncs, 1, kNcSigs);
    const KilnGateFunctionsApi* api = core.table();

    uintptr_t seen_nc = 1, seen_normal = 0;
    KilnGameFuncSubDesc sd{};
    sd.size = sizeof(sd);
    sd.func_id = 0x00990600u;
    sd.phase = KILN_GF_PHASE_BEFORE;
    sd.flags = KILN_GF_SUB_NO_CALLER;
    KilnHandle h_nc = 0;
    check(api->subscribe(1, &sd, [](KilnGameFuncCall* call, void* u) {
        *static_cast<uintptr_t*>(u) = call->caller;
    }, &seen_nc, &h_nc) == KILN_OK, "no-caller: subscribe BEFORE with KILN_GF_SUB_NO_CALLER");

    auto [tramp, tuser] = c.host.installed_entry_trampolines[0];
    KilnCallFrame f{};
    check(tramp(&f, tuser) == KILN_TYPED_CONTINUE && c.caller_lookups.load() == 0 && seen_nc == 0,
          "no-caller: BeforeOnly with NO_CALLER skips env.caller_at_slot");

    // Adding a normal subscriber (no NO_CALLER) immediately re-enables caller resolution.
    sd.flags = 0;
    KilnHandle h_norm = 0;
    check(api->subscribe(2, &sd, [](KilnGameFuncCall* call, void* u) {
        *static_cast<uintptr_t*>(u) = call->caller;
    }, &seen_normal, &h_norm) == KILN_OK, "no-caller: subscribe normal BEFORE");
    check(tramp(&f, tuser) == KILN_TYPED_CONTINUE && c.caller_lookups.load() == 1 && seen_normal != 0 &&
              seen_nc == seen_normal,
          "no-caller: normal subscriber restores caller lookup for the plan");

    // Removing the normal subscriber drops caller lookups back to 0.
    check(api->unsubscribe(h_norm) == KILN_OK, "no-caller: unsubscribe normal BEFORE");
    seen_nc = 1;
    check(tramp(&f, tuser) == KILN_TYPED_CONTINUE && c.caller_lookups.load() == 1 && seen_nc == 0,
          "no-caller: unsubscribing normal subscriber skips caller lookup again");
    check(api->unsubscribe(h_nc) == KILN_OK, "no-caller: unsubscribe BEFORE");

    // AfterOnly live fast path with KILN_GF_SUB_NO_CALLER also skips caller lookup.
    sd.phase = KILN_GF_PHASE_AFTER;
    sd.flags = KILN_GF_SUB_NO_CALLER;
    KilnHandle h_after = 0;
    seen_nc = 1;
    check(api->subscribe(1, &sd, [](KilnGameFuncCall* call, void* u) {
        *static_cast<uintptr_t*>(u) = call->caller;
    }, &seen_nc, &h_after) == KILN_OK, "no-caller: subscribe AFTER with NO_CALLER");
    check(tramp(&f, tuser) == KILN_TYPED_SKIP && c.caller_lookups.load() == 1 && seen_nc == 0,
          "no-caller: AfterOnly live fast path skips caller lookup");
    check(api->unsubscribe(h_after) == KILN_OK, "no-caller: unsubscribe AFTER");

    // Tap trampoline honors KILN_GF_SUB_NO_CALLER too.
    KilnGameFuncTapDesc td{};
    td.size = sizeof(td);
    td.func_id = 0x00990600u;
    td.tap_index = 0;
    td.mode = KILN_GF_TAP_OBSERVE;
    td.flags = KILN_GF_SUB_NO_CALLER | KILN_GF_SUB_TYPED_ISOLATED;
    KilnHandle ht_nc = 0, ht_norm = 0;
    seen_nc = 1;
    check(api->subscribe_tap(1, &td, [](KilnRegisters*, uintptr_t caller, void* u) {
        *static_cast<uintptr_t*>(u) = caller;
    }, &seen_nc, &ht_nc) == KILN_OK, "no-caller: subscribe tap with NO_CALLER");

    auto [ttramp, ttuser] = c.host.installed_tap_trampolines[{0u, 0u}];
    KilnRegisters regs{};
    ttramp(&regs, ttuser);
    check(c.caller_lookups.load() == 1 && seen_nc == 0, "no-caller: tap_trampoline skips caller lookup");

    td.flags = 0;
    seen_normal = 0;
    check(api->subscribe_tap(2, &td, [](KilnRegisters*, uintptr_t caller, void* u) {
        *static_cast<uintptr_t*>(u) = caller;
    }, &seen_normal, &ht_norm) == KILN_OK, "no-caller: subscribe normal tap");
    ttramp(&regs, ttuser);
    check(c.caller_lookups.load() == 2 && seen_normal != 0, "no-caller: normal tap restores caller lookup");
    api->unsubscribe(ht_norm);
    seen_nc = 1;
    ttramp(&regs, ttuser);
    check(c.caller_lookups.load() == 2 && seen_nc == 0, "no-caller: removing normal tap skips caller lookup again");
    api->unsubscribe(ht_nc);
}

void test_sampled_timing_and_fast_paths() {
    static const KilnSigArg kIntArgs[] = {
        {{"a", 1}, KILN_SIG_U64, 8u},
        {{"b", 1}, KILN_SIG_U64, 8u},
    };
    static const KilnSigArg kFpArgs[] = {
        {{"x", 1}, KILN_SIG_F32, 4u},
        {{"b", 1}, KILN_SIG_U64, 8u},
    };
    static const FuncDesc kFastFuncs[] = {
        {"fast.int", "Fast Int", "fast/Int", "", 0x00990610u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER | KILN_GF_MODE_CANCEL,
         2u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
        {"fast.fp", "Fast Fp", "fast/Fp", "", 0x00990611u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER | KILN_GF_MODE_CANCEL,
         2u, 0u, KILN_SIG_F64, 8u, false, nullptr, 0u},
    };
    static const KilnSig kFastSigs[] = {
        {sizeof(KilnSig), 2u, kIntArgs, KILN_SIG_U64, 8u, 0u, {}},
        {sizeof(KilnSig), 2u, kFpArgs, KILN_SIG_F64, 8u, 0u, {}},
    };

    struct FakeClock {
        static uint64_t now() noexcept {
            static uint64_t t = 1000;
            t += 50;  // 50 ticks (< kFastTicks = 2000) per timed handler call
            return t;
        }
    };

    struct State {
        MockHost host;
        kiln::hooks::timing::Counter int_counter;
        kiln::hooks::timing::Counter fp_counter;
        std::atomic<int> timed_calls{0};
        std::atomic<int> guarded_calls{0};
        bool throw_orig = false;
        void* fault_user = nullptr;
    };
    auto st = std::make_unique<State>();
    st->host.symbols["fast/Int"] = st->host.image_base + 0x180000;
    st->host.symbols["fast/Fp"] = st->host.image_base + 0x180100;

    static State* g_st = nullptr;
    g_st = st.get();

    GameFunctionsEnv env = st->host.make_env(true);
    env.account_is_timing_counter = true;
    env.subscriber_account = [](void*, KilnHandle, std::string_view, std::string_view label) -> void* {
        return label == "fast.int" ? static_cast<void*>(&g_st->int_counter) : static_cast<void*>(&g_st->fp_counter);
    };
    env.guarded_invoke_sub = [](void*, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user,
                                volatile const bool*) -> bool {
        g_st->guarded_calls.fetch_add(1, std::memory_order_relaxed);
        fn(call, user);
        return !(g_st->fault_user && g_st->fault_user == user);
    };
    env.timed_invoke_sub = [](void*, void* account, KilnGameFuncFn fn, KilnGameFuncCall* call, void* user,
                              volatile const bool*) -> bool {
        g_st->timed_calls.fetch_add(1, std::memory_order_relaxed);
        kiln::hooks::timing::Scope<FakeClock> scope(*static_cast<kiln::hooks::timing::Counter*>(account));
        fn(call, user);
        return !(g_st->fault_user && g_st->fault_user == user);
    };
    env.call_original_frame = [](void*, KilnCallFrame* f) -> KilnResult {
        if (g_st->throw_orig) throw std::runtime_error("orig-unwind");
        f->rax = f->gpr[0] + 100;
        const double ret_d = 3.25;
        std::memcpy(f->xmm0r, &ret_d, sizeof(ret_d));
        return KILN_OK;
    };

    GameFunctionsCore core(env, kFastFuncs, 2, kFastSigs);
    const KilnGateFunctionsApi* api = core.table();

    // 1. BeforeOnly integer-only path: 64 warmup calls through timed_invoke_sub, then 31/32 via guarded_invoke_sub!
    int hits = 0;
    KilnGameFuncSubDesc sd{};
    sd.size = sizeof(sd);
    sd.func_id = 0x00990610u;
    sd.phase = KILN_GF_PHASE_BEFORE;
    sd.flags = KILN_GF_SUB_NO_CALLER;
    KilnHandle h_int = 0;
    check(api->subscribe(1, &sd, [](KilnGameFuncCall* c, void* u) {
        ++*static_cast<int*>(u);
        c->frame->gpr[0] += 1;
    }, &hits, &h_int) == KILN_OK, "fast-path: sub BeforeOnly int");

    auto [tramp_int, tuser_int] = st->host.installed_entry_trampolines[0];
    KilnCallFrame f{};
    for (int i = 0; i < 64; ++i) {
        f.gpr[0] = static_cast<uint64_t>(i);
        check(tramp_int(&f, tuser_int) == KILN_TYPED_CONTINUE && f.gpr[0] == static_cast<uint64_t>(i + 1),
              "fast-path: warmup call");
    }
    check(st->timed_calls.load() == 64 && st->guarded_calls.load() == 0,
          "fast-path: 64 warmup calls route through timed_invoke_sub");
    auto snap = st->int_counter.read();
    check(snap.calls == 64 && snap.ticks == 64 * 50, "fast-path: warmup counter exact");

    // Steady-state 100 calls: c = 64..163 -> c % 32 == 0 at 64, 96, 128, 160 (4 timed, 96 guarded).
    for (int i = 0; i < 100; ++i) {
        f.gpr[0] = 10;
        (void)tramp_int(&f, tuser_int);
    }
    check(st->timed_calls.load() == 68 && st->guarded_calls.load() == 96,
          "fast-path: steady state routes 31/32 directly to guarded_invoke_sub and 1/32 to timed_invoke_sub");
    snap = st->int_counter.read();
    check(snap.calls == 164 && snap.ticks == 164 * 50,
          "fast-path: sampled counter preserves exact calls and estimated ticks");

    // force_exact forces every call back through timed_invoke_sub until step_done clears it.
    kiln::hooks::timing::force_exact(1);
    const int timed_before_exact = st->timed_calls.load();
    const int guarded_before_exact = st->guarded_calls.load();
    for (int i = 0; i < 10; ++i) (void)tramp_int(&f, tuser_int);
    kiln::hooks::timing::step_done();
    check(st->timed_calls.load() == timed_before_exact + 10 && st->guarded_calls.load() == guarded_before_exact,
          "fast-path: force_exact bypasses sampled shortcut");

    // 2. Nested dispatch while timed_invoke_sub is active must NOT take the sampled shortcut for the inner call.
    KilnGameFuncSubDesc sd_fp{};
    sd_fp.size = sizeof(sd_fp);
    sd_fp.func_id = 0x00990611u;
    sd_fp.phase = KILN_GF_PHASE_BEFORE;
    sd_fp.flags = KILN_GF_SUB_NO_CALLER;
    int fp_hits = 0;
    KilnHandle h_fp = 0;
    check(api->subscribe(1, &sd_fp, [](KilnGameFuncCall*, void* u) {
        ++*static_cast<int*>(u);
    }, &fp_hits, &h_fp) == KILN_OK, "fast-path: sub BeforeOnly fp");
    auto [tramp_fp, tuser_fp] = st->host.installed_entry_trampolines[1];
    // Warm up fp_counter to sampled state (65 calls so next call is c=65, (c&31)!=0).
    for (int i = 0; i < 65; ++i) (void)tramp_fp(&f, tuser_fp);
    check(st->fp_counter.read().calls == 65, "fast-path: fp counter warmed up");

    // Subscribe an outer handler on fast.int that invokes fast.fp while outer is measured (via force_exact).
    api->unsubscribe(h_int);
    struct NestCtx {
        KilnTypedFn inner_tramp;
        void* inner_user;
    } nest{tramp_fp, tuser_fp};
    KilnHandle h_outer = 0;
    check(api->subscribe(1, &sd, [](KilnGameFuncCall*, void* u) {
        auto* n = static_cast<NestCtx*>(u);
        KilnCallFrame inner{};
        (void)n->inner_tramp(&inner, n->inner_user);
    }, &nest, &h_outer) == KILN_OK, "fast-path: sub nested outer");
    // Prime fast.int counter so call % 32 == 0 forces outer through timed_invoke_sub (without force_exact!).
    while ((st->int_counter.read().calls & kiln::hooks::timing::Counter::kSampleMask) != 0) {
        st->int_counter.add(50);
    }
    const int timed_before_nest = st->timed_calls.load();
    const int guarded_before_nest = st->guarded_calls.load();
    (void)tramp_int(&f, tuser_int);
    check(st->timed_calls.load() == timed_before_nest + 2 && st->guarded_calls.load() == guarded_before_nest,
          "fast-path: inner dispatch during active timed_invoke_sub routes through timed_invoke_sub");
    api->unsubscribe(h_outer);

    // 2b. An outer raw kiln.hooks Scope<FakeClock> (outside game_functions) must also block the sampled shortcut
    // so the outer timer is paused instead of double-counting; Pause<FakeClock> restores the fast path.
    {
        kiln::hooks::timing::Counter raw_outer;
        const int timed_b = st->timed_calls.load();
        const int guarded_b = st->guarded_calls.load();
        {
            kiln::hooks::timing::Scope<FakeClock> outer_scope(raw_outer);
            (void)tramp_fp(&f, tuser_fp);  // must route through timed_invoke_sub to pause outer_scope
            check(st->timed_calls.load() == timed_b + 1 && st->guarded_calls.load() == guarded_b,
                  "fast-path: outer raw Scope<Clock> routes inner subscriber through timed_invoke_sub");
            {
                kiln::hooks::timing::Pause<FakeClock> paused;
                (void)tramp_fp(&f, tuser_fp);  // outer paused -> sampled shortcut allowed again
                check(st->timed_calls.load() == timed_b + 1 && st->guarded_calls.load() == guarded_b + 1,
                      "fast-path: Pause<Clock> re-enables sampled guarded_invoke_sub shortcut");
            }
        }
    }

    // 3. Fault rollback on BeforeOnly integer-only guarded fast path (specifically on an unsampled guarded_invoke_sub call).
    int disabled_int_before = 0;
    sd.on_disabled = [](KilnHandle, void* u) { ++*static_cast<int*>(u); };
    KilnHandle h_fault_int = 0;
    check(api->subscribe(2, &sd, [](KilnGameFuncCall* c, void*) {
        c->frame->gpr[0] = 0xBAD0;
        c->frame->gpr[1] = 0xBAD1;
        c->frame->gpr[2] = 0xBAD2;
        c->frame->gpr[3] = 0xBAD3;
        c->frame->rax = 0xBAD4;
        c->flags |= KILN_GF_CALL_CANCELLED;
    }, &disabled_int_before, &h_fault_int) == KILN_OK, "fast-path: sub faulting int BEFORE");
    f.gpr[0] = 11; f.gpr[1] = 22; f.gpr[2] = 33; f.gpr[3] = 44; f.rax = 55;
    st->fault_user = &disabled_int_before;
    const uintptr_t verdict_int = tramp_int(&f, tuser_int);
    st->fault_user = nullptr;
    check(verdict_int == KILN_TYPED_CONTINUE && f.gpr[0] == 11 && f.gpr[1] == 22 && f.gpr[2] == 33 &&
              f.gpr[3] == 44 && f.rax == 55 && disabled_int_before == 1,
          "fast-path: faulting int BeforeOnly rolls back gpr[0..3]+rax+cancel and fires on_disabled");

    // 4. Fault rollback on BeforeOnly FP guarded path (restores xmm[0] and xmm0r too).
    api->unsubscribe(h_fp);
    int disabled_fp_before = 0;
    sd_fp.on_disabled = [](KilnHandle, void* u) { ++*static_cast<int*>(u); };
    KilnHandle h_fault_fp = 0;
    check(api->subscribe(2, &sd_fp, [](KilnGameFuncCall* c, void*) {
        c->frame->gpr[0] = 0xDEAD;
        const float bad_f = -999.0f;
        const double bad_d = -1234.5;
        std::memcpy(c->frame->xmm[0], &bad_f, sizeof(bad_f));
        std::memcpy(c->frame->xmm0r, &bad_d, sizeof(bad_d));
        c->flags |= KILN_GF_CALL_CANCELLED;
    }, &disabled_fp_before, &h_fault_fp) == KILN_OK, "fast-path: sub faulting fp BEFORE");
    const float good_f = 1.5f;
    const double good_d = 7.25;
    std::memset(&f, 0, sizeof(f));
    f.gpr[0] = 77;
    std::memcpy(f.xmm[0], &good_f, sizeof(good_f));
    std::memcpy(f.xmm0r, &good_d, sizeof(good_d));
    st->fault_user = &disabled_fp_before;
    const uintptr_t verdict_fp = tramp_fp(&f, tuser_fp);
    st->fault_user = nullptr;
    float got_f = 0.0f;
    double got_d = 0.0;
    std::memcpy(&got_f, f.xmm[0], sizeof(got_f));
    std::memcpy(&got_d, f.xmm0r, sizeof(got_d));
    check(verdict_fp == KILN_TYPED_CONTINUE && f.gpr[0] == 77 && got_f == good_f && got_d == good_d &&
              disabled_fp_before == 1,
          "fast-path: faulting fp BeforeOnly rolls back gpr+xmm+xmm0r and fires on_disabled");

    // 5. AfterOnly live fast path: normal return mutation, sampled timing, fault rollback, and unwind safety!
    KilnGameFuncSubDesc sd_after{};
    sd_after.size = sizeof(sd_after);
    sd_after.func_id = 0x00990610u;
    sd_after.phase = KILN_GF_PHASE_AFTER;
    sd_after.flags = KILN_GF_SUB_NO_CALLER;
    struct AfterProbe {
        int normal_runs = 0;
        int unwind_runs = 0;
        int disabled = 0;
    } ap;
    sd_after.on_disabled = [](KilnHandle, void* u) { ++static_cast<AfterProbe*>(u)->disabled; };
    KilnHandle h_after = 0;
    check(api->subscribe(1, &sd_after, [](KilnGameFuncCall* c, void* u) {
        auto* p = static_cast<AfterProbe*>(u);
        if ((c->flags & KILN_GF_CALL_UNWINDING) != 0) {
            ++p->unwind_runs;
        } else {
            ++p->normal_runs;
            c->frame->rax += 5;
        }
    }, &ap, &h_after) == KILN_OK, "fast-path: sub AfterOnly int");

    const int guarded_before_after = st->guarded_calls.load();
    f = KilnCallFrame{};
    f.gpr[0] = 20;
    check(tramp_int(&f, tuser_int) == KILN_TYPED_SKIP && f.rax == 125 && ap.normal_runs == 1,
          "fast-path: AfterOnly live runs original + AFTER and returns KILN_TYPED_SKIP");
    for (int i = 0; i < 40; ++i) (void)tramp_int(&f, tuser_int);
    check(st->guarded_calls.load() > guarded_before_after + 30,
          "fast-path: AfterOnly live takes sampled guarded_invoke_sub shortcut");

    // Unwind on AfterOnly live fast path: original throws -> AFTER runs with KILN_GF_CALL_UNWINDING and throw propagates.
    st->throw_orig = true;
    bool caught_unwind = false;
    try {
        (void)tramp_int(&f, tuser_int);
    } catch (const std::runtime_error&) {
        caught_unwind = true;
    }
    st->throw_orig = false;
    check(caught_unwind && ap.unwind_runs == 1,
          "fast-path: AfterOnly live delivers AFTER with KILN_GF_CALL_UNWINDING on original unwind");

    // Fault rollback on AfterOnly live fast path (integer return).
    f = KilnCallFrame{};
    f.gpr[0] = 20;
    st->fault_user = &ap;
    check(tramp_int(&f, tuser_int) == KILN_TYPED_SKIP && f.rax == 120 && ap.disabled == 1,
          "fast-path: faulting int AfterOnly live rolls back rax to original return and fires on_disabled");
    st->fault_user = nullptr;

    // Fault rollback on AfterOnly live fast path (FP return -> xmm0r rolled back).
    int disabled_fp_after = 0;
    KilnGameFuncSubDesc sd_fp_after{};
    sd_fp_after.size = sizeof(sd_fp_after);
    sd_fp_after.func_id = 0x00990611u;
    sd_fp_after.phase = KILN_GF_PHASE_AFTER;
    sd_fp_after.flags = KILN_GF_SUB_NO_CALLER;
    sd_fp_after.on_disabled = [](KilnHandle, void* u) { ++*static_cast<int*>(u); };
    KilnHandle h_fp_after = 0;
    check(api->subscribe(2, &sd_fp_after, [](KilnGameFuncCall* c, void*) {
        const double bad_d = -42.0;
        std::memcpy(c->frame->xmm0r, &bad_d, sizeof(bad_d));
    }, &disabled_fp_after, &h_fp_after) == KILN_OK, "fast-path: sub AfterOnly fp");
    f = KilnCallFrame{};
    st->fault_user = &disabled_fp_after;
    check(tramp_fp(&f, tuser_fp) == KILN_TYPED_SKIP, "fast-path: faulting fp AfterOnly live returns SKIP");
    st->fault_user = nullptr;
    got_d = 0.0;
    std::memcpy(&got_d, f.xmm0r, sizeof(got_d));
    check(got_d == 3.25 && disabled_fp_after == 1,
          "fast-path: faulting fp AfterOnly live rolls back xmm0r to original return and fires on_disabled");

    // 6. Without guarded_invoke_sub, account_is_timing_counter MUST keep routing through timed_invoke_sub
    // (never silently bypass SEH/fault guarding), and temporary KilnSigArg arrays passed to constructor must not dangle.
    {
        MockHost host2;
        host2.symbols["tmp/Fp"] = host2.image_base + 0x190000;
        static kiln::hooks::timing::Counter tmp_counter;
        static std::atomic<int> tmp_timed{0};
        tmp_timed.store(0);
        GameFunctionsEnv env2 = host2.make_env(true);
        env2.account_is_timing_counter = true;
        env2.guarded_invoke_sub = nullptr;
        env2.subscriber_account = [](void*, KilnHandle, std::string_view, std::string_view) -> void* {
            return &tmp_counter;
        };
        env2.timed_invoke_sub = [](void*, void* account, KilnGameFuncFn fn, KilnGameFuncCall* c, void* u,
                                   volatile const bool*) -> bool {
            tmp_timed.fetch_add(1, std::memory_order_relaxed);
            kiln::hooks::timing::Scope<FakeClock> sc(*static_cast<kiln::hooks::timing::Counter*>(account));
            fn(c, u);
            return true;
        };
        static const FuncDesc kTmpFuncs[] = {
            {"tmp.fp", "Tmp Fp", "tmp/Fp", "", 0x00990620u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
             KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_BEFORE, 1u, 0u, KILN_SIG_U64, 8u, false, nullptr, 0u},
        };
        std::unique_ptr<GameFunctionsCore> core2;
        {
            // Heap-allocated sig args freed immediately after construction (ASan catches any later read).
            auto tmp_args = std::make_unique<KilnSigArg[]>(1);
            tmp_args[0] = {{"x", 1}, KILN_SIG_F32, 4u};
            KilnSig tmp_sig{sizeof(KilnSig), 1u, tmp_args.get(), KILN_SIG_U64, 8u, 0u, {}};
            core2 = std::make_unique<GameFunctionsCore>(env2, kTmpFuncs, 1, &tmp_sig);
        }
        KilnGameFuncSubDesc sd2{};
        sd2.size = sizeof(sd2);
        sd2.func_id = 0x00990620u;
        sd2.phase = KILN_GF_PHASE_BEFORE;
        sd2.flags = KILN_GF_SUB_NO_CALLER;
        KilnHandle h2 = 0;
        check(core2->table()->subscribe(1, &sd2, [](KilnGameFuncCall*, void*) {}, nullptr, &h2) == KILN_OK,
              "fast-path: subscribe after temporary KilnSigArg array freed");
        auto [tramp2, tuser2] = host2.installed_entry_trampolines[0];
        KilnCallFrame f2{};
        for (int i = 0; i < 80; ++i) (void)tramp2(&f2, tuser2);
        check(tmp_timed.load() == 80,
              "fast-path: missing guarded_invoke_sub keeps routing every call through timed_invoke_sub");
    }
}

void test_open_stability_tiers_and_first_use_logging() {
    static const TapDesc kOpenTaps[] = {
        {"svcTap", "open/SvcTap", "open.cap", KILN_GF_TAP_MODIFY, false,
         KILN_GF_REG_RAX | KILN_GF_REG_RCX, KILN_GF_REG_RAX},
        {"intTap", "open/IntTap", "", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RAX, 0ull},
    };
    static const FuncDesc kOpenFuncs[] = {
        {"open.adv", "Open Adv", "open/Adv", "", 0x00990400u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_ADVANCED, KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE, 1u, 0u,
         KILN_SIG_U64, 8u, false, nullptr, 0u},
        {"open.svc", "Open Svc", "open/Svc", "open.cap", 0x00990401u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_SERVER_TICK,
         KILN_GF_STABILITY_SERVICE,
         KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER, 1u, 0u,
         KILN_SIG_U64, 8u, false, &kOpenTaps[0], 1u},
        {"open.int", "Open Int", "open/Int", "", 0x00990402u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_INTERNAL,
         KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER, 1u, 0u,
         KILN_SIG_U64, 8u, false, &kOpenTaps[1], 1u},
        {"open.tapsOnly", "Open Taps Only", "open/TapsOnly", "", 0x00990403u, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
         KILN_GF_STABILITY_INTERNAL, 0u, 0u, 0u, KILN_SIG_VOID, 0u, false, &kOpenTaps[1], 1u},
    };

    MockHost host;
    host.side = KILN_SIDE_SERVER;
    host.symbols["open/Adv"] = host.image_base + 0x160000;
    host.symbols["open/Svc"] = host.image_base + 0x161000;
    host.symbols["open/SvcTap"] = host.image_base + 0x161040;
    host.symbols["open/Int"] = host.image_base + 0x162000;
    host.symbols["open/IntTap"] = host.image_base + 0x162040;
    host.symbols["open/TapsOnly"] = host.image_base + 0x163000;

    // Four distinct owner kinds: Kiln service, native mod, bind_foreign sub-owner, C# mod (+ reloaded C# mod)
    const KilnOwner kService = 10;
    const KilnOwner kNativeMod = 20;
    const KilnOwner kForeignSub = 30;
    const KilnOwner kCSharpMod = 40;
    const KilnOwner kCSharpModReload = 41;
    host.owner_names[kService] = "service:kiln-chat.dll";
    host.owner_names[kNativeMod] = "native:sample-mod";
    host.owner_names[kForeignSub] = "greeneye:submod";
    host.owner_names[kCSharpMod] = "mod:managed-mod";
    host.owner_names[kCSharpModReload] = "mod:managed-mod";
    host.advanced_mod_owners = {kNativeMod, kForeignSub, kCSharpMod, kCSharpModReload};

    struct UseNote {
        KilnOwner owner;
        std::string who, func;
        uint32_t stability;
    };
    static std::mutex use_mu;
    static std::vector<UseNote> uses;
    static std::vector<std::string> aliases;
    {
        std::lock_guard l(use_mu);
        uses.clear();
        aliases.clear();
    }

    GameFunctionsEnv env = host.make_env(true);
    env.add_link_alias = [](void*, KilnHandle, std::string_view name) {
        std::lock_guard l(use_mu);
        aliases.emplace_back(name);
    };
    env.report_non_advanced_use = [](void*, KilnOwner o, std::string_view who, std::string_view fn, uint32_t st) {
        std::lock_guard l(use_mu);
        uses.push_back(UseNote{o, std::string(who), std::string(fn), st});
    };

    GameFunctionsCore core(env, kOpenFuncs, 4);
    const KilnGateFunctionsApi* api = core.table();

    // Initially no nonAdvancedUses key in report_json.
    {
        const json rep0 = json::parse(core.report_json_string());
        check(!rep0.contains("nonAdvancedUses"), "open-tier: report_json omits nonAdvancedUses when empty");
    }

    // 1. Modes, thread, capability refusals still fire and emit NO non-advanced use note!
    KilnCallFrame frame{};
    uintptr_t tgt = 0;
    check(api->call(kNativeMod, 0x00990403u, &frame) == KILN_GF_ERR_MODE_DENIED,
          "open-tier: taps-only internal entry refuses call with MODE_DENIED");
    host.threads[KILN_GF_THREAD_SERVER_TICK] = false;
    check(api->call(kNativeMod, 0x00990401u, &frame) == KILN_ERR_WRONG_THREAD,
          "open-tier: wrong thread still refuses call on SERVICE entry");
    host.threads[KILN_GF_THREAD_SERVER_TICK] = true;
    host.features["open.cap"] = false;
    check(api->call(kNativeMod, 0x00990401u, &frame) == KILN_ERR_UNAVAILABLE,
          "open-tier: capability off still refuses call on SERVICE entry");
    {
        KilnGameFuncSubDesc ds{};
        ds.size = sizeof(ds);
        ds.func_id = 0x00990401u;
        ds.phase = KILN_GF_PHASE_BEFORE;
        KilnHandle htmp = 0;
        check(api->subscribe(kNativeMod, &ds, [](KilnGameFuncCall*, void*) {}, nullptr, &htmp) == KILN_ERR_UNAVAILABLE,
              "open-tier: capability off refuses subscribe on SERVICE entry");
    }
    host.features["open.cap"] = true;
    {
        std::lock_guard l(use_mu);
        check(uses.empty(), "open-tier: refused calls/subscribes emit zero first-use notes");
    }

    // 2. Service owner using SERVICE / INTERNAL emits zero non-advanced notes, adds link alias.
    KilnGameFuncSubDesc d{};
    d.size = sizeof(d);
    d.func_id = 0x00990401u;
    d.phase = KILN_GF_PHASE_BEFORE;
    d.priority = std::numeric_limits<int32_t>::min();  // engine boundary
    static std::vector<std::string> order_log;
    order_log.clear();
    KilnHandle h_svc_b = 0;
    check(api->subscribe(kService, &d, [](KilnGameFuncCall*, void*) { order_log.push_back("svc"); }, nullptr,
                         &h_svc_b) == KILN_OK,
          "open-tier: service subscribes at engine boundary on SERVICE entry");
    check(api->call(kService, 0x00990401u, &frame) == KILN_OK &&
              api->call(kService, 0x00990402u, &frame) == KILN_OK,
          "open-tier: service calls SERVICE and INTERNAL entries");
    {
        std::lock_guard l(use_mu);
        check(uses.empty(), "open-tier: Kiln service never triggers non-advanced mod note");
        check(aliases.size() == 1 && aliases[0] == "service:kiln-chat.dll", "open-tier: service adds link alias");
    }

    // 3. Capability dynamically held AFTER already hooked still refuses new subscribe!
    host.features["open.cap"] = false;
    {
        KilnHandle h_held = 0;
        check(api->subscribe(kNativeMod, &d, [](KilnGameFuncCall*, void*) {}, nullptr, &h_held) == KILN_ERR_UNAVAILABLE,
              "open-tier: capability turned off after hook install refuses new subscribe");
    }
    host.features["open.cap"] = true;

    // 4. Native mod, bind_foreign sub-owner, and C# mod all succeed on SERVICE and INTERNAL;
    //    engine boundary still keeps mod ABOVE Kiln's own observer; no link alias added for mods!
    KilnHandle h_nat_b = 0, h_sub_b = 0, h_cs_b = 0, h_nat_int = 0, h_sub_tap = 0;
    check(api->subscribe(kNativeMod, &d, [](KilnGameFuncCall*, void*) { order_log.push_back("native"); }, nullptr,
                         &h_nat_b) == KILN_OK,
          "open-tier: native mod subscribes at INT32_MIN on SERVICE entry");
    check(api->subscribe(kForeignSub, &d, [](KilnGameFuncCall*, void*) { order_log.push_back("sub"); }, nullptr,
                         &h_sub_b) == KILN_OK,
          "open-tier: bind_foreign sub-owner subscribes on SERVICE entry");
    d.flags = KILN_GF_SUB_ADVANCED_MOD;
    check(api->subscribe(kCSharpMod, &d, [](KilnGameFuncCall*, void*) { order_log.push_back("cs"); }, nullptr,
                         &h_cs_b) == KILN_OK,
          "open-tier: C# mod subscribes on SERVICE entry");
    d.flags = 0;

    // Dispatch: all three mods at INT32_MIN must run BEFORE (above) Kiln's engine-boundary subscriber!
    check(api->invoke_hook_for_test(0x00990401u, &frame, 0) == KILN_OK, "open-tier: dispatch SERVICE entry");
    check(order_log.size() == 4 && order_log[3] == "svc",
          "open-tier: engine boundary still keeps Kiln's service below mods at INT32_MIN on SERVICE entry");

    // Link aliases: none added for mods
    {
        std::lock_guard l(use_mu);
        check(aliases.size() == 1, "open-tier: mods never add link aliases on SERVICE entry");
    }

    // 5. Tap with KILN_GF_SUB_TYPED_ISOLATED on SERVICE entry: succeeds for mod, but write_mask still enforced!
    KilnGameFuncTapDesc td{};
    td.size = sizeof(td);
    td.func_id = 0x00990401u;
    td.tap_index = 0;
    td.mode = KILN_GF_TAP_MODIFY;
    td.flags = KILN_GF_SUB_TYPED_ISOLATED | KILN_GF_SUB_ADVANCED_MOD;
    check(api->subscribe_tap(kForeignSub, &td, [](KilnRegisters* r, uintptr_t, void*) {
        r->rax = 777;
        r->rcx = 999;  // outside write_mask (only RAX writable)
    }, nullptr, &h_sub_tap) == KILN_OK,
          "open-tier: bind_foreign sub-owner subscribes to SERVICE tap");
    KilnRegisters regs{};
    regs.rax = 1;
    regs.rcx = 42;
    check(api->trigger_tap_for_test(0x00990401u, 0, &regs, 0) == KILN_OK && regs.rax == 777 && regs.rcx == 42,
          "open-tier: TYPED_ISOLATED ignored for mod on SERVICE tap (write_mask still enforced)");

    // 6. INTERNAL entry: subscribe, call, call_ex, prepare_call all work for native mod, sub-owner, C# mod.
    d.func_id = 0x00990402u;
    d.priority = 0;
    check(api->subscribe(kNativeMod, &d, [](KilnGameFuncCall*, void*) {}, nullptr, &h_nat_int) == KILN_OK,
          "open-tier: native mod subscribes on INTERNAL entry");
    for (int i = 0; i < 20; ++i) {
        check(api->call(kNativeMod, 0x00990402u, &frame) == KILN_OK, "open-tier: repeated call INTERNAL");
        check(api->call_ex(kForeignSub, 0x00990402u, &frame, 0, KILN_GF_CALL_EX_BYPASS_ALL) == KILN_OK,
              "open-tier: repeated call_ex INTERNAL");
        check(api->prepare_call(kCSharpMod, 0x00990402u, 0, 0, &tgt) == KILN_OK,
              "open-tier: repeated prepare_call INTERNAL");
    }
    // Reloaded C# mod (new owner id, same name "mod:managed-mod") should NOT duplicate the first-use note!
    check(api->prepare_call(kCSharpModReload, 0x00990402u, 0, 0, &tgt) == KILN_OK,
          "open-tier: reloaded mod prepare_call INTERNAL");
    // ADVANCED entry never triggers a non-advanced note
    check(api->call(kNativeMod, 0x00990400u, &frame) == KILN_OK, "open-tier: call ADVANCED entry");

    // 7. Catalog projection (subscribe_observer) STILL refuses non-ADVANCED with KILN_GF_ERR_STABILITY_DENIED!
    {
        KilnGameFuncSubDesc cd{};
        cd.size = sizeof(cd);
        cd.func_id = 0x00990401u;  // SERVICE
        cd.phase = KILN_GF_PHASE_OBSERVE;
        cd.flags = KILN_GF_SUB_CHECKED;
        cd.destroy_user = [](void*) {};
        cd.on_disabled = [](KilnHandle, void*) {};
        KilnHandle ch = 0;
        int dummy = 0;
        // observer_available returns false for non-ADVANCED, so subscribe_observer returns UNAVAILABLE before subscribe_impl.
        check(!core.observer_available(0x00990401u) && !core.observer_available(0x00990402u),
              "open-tier: catalog observer_available still false for SERVICE and INTERNAL");
        check(core.subscribe_observer(kService, &cd, [](KilnGameFuncCall*, void*) {}, &dummy, &ch) ==
                  KILN_ERR_UNAVAILABLE,
              "open-tier: catalog subscribe_observer still rejects SERVICE");
    }

    // 8. Verify exact first-use notes: 1 per (mod, function) across all repeated calls/subscribes/taps/reloads!
    // Expected 6 pairs:
    //   (native:sample-mod, open.svc), (greeneye:submod, open.svc), (mod:managed-mod, open.svc),
    //   (native:sample-mod, open.int), (greeneye:submod, open.int), (mod:managed-mod, open.int).
    {
        std::lock_guard l(use_mu);
        check(uses.size() == 6, "open-tier: exactly 6 unique (mod, non-advanced function) notes emitted, got " +
                                    std::to_string(uses.size()));
    }
    const json rep = json::parse(core.report_json_string());
    check(rep.contains("nonAdvancedUses") && rep["nonAdvancedUses"].is_array() &&
              rep["nonAdvancedUses"].size() == 6,
          "open-tier: report_json records all 6 nonAdvancedUses entries");
    bool found_expected_msg = false;
    for (const auto& item : rep["nonAdvancedUses"]) {
        if (item.value("mod", "") == "greeneye:submod" && item.value("function", "") == "open.int") {
            found_expected_msg =
                item.value("tier", "") == "internal" &&
                item.value("message", "") ==
                    "greeneye:submod uses open.int, which is internal: it may change in any Kiln release.";
        }
    }
    check(found_expected_msg, "open-tier: report_json nonAdvancedUses carries exact expected message text");

    for (KilnHandle h : {h_svc_b, h_nat_b, h_sub_b, h_cs_b, h_nat_int, h_sub_tap}) api->unsubscribe(h);
}

// A host runs its mods as many owners that call the same functions every frame. Only the first call of each mod may look
// up its name and take the core's lock; every later one has to know it without either.
void test_first_use_note_stays_off_the_hot_path() {
    constexpr uint32_t kFns = 10;
    constexpr uint32_t kMods = 80;
    static const char* const kIds[kFns] = {"many.f0", "many.f1", "many.f2", "many.f3", "many.f4",
                                           "many.f5", "many.f6", "many.f7", "many.f8", "many.f9"};
    static const char* const kSyms[kFns] = {"many/F0", "many/F1", "many/F2", "many/F3", "many/F4",
                                            "many/F5", "many/F6", "many/F7", "many/F8", "many/F9"};
    std::vector<FuncDesc> funcs;
    MockHost host;
    host.side = KILN_SIDE_SERVER;
    for (uint32_t i = 0; i < kFns; ++i) {
        funcs.push_back({kIds[i], kIds[i], kSyms[i], "", 0x00990500u + i, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
                         KILN_GF_STABILITY_SERVICE, KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE, 1u, 0u, KILN_SIG_U64, 8u,
                         false, nullptr, 0u});
        host.symbols[kSyms[i]] = host.image_base + 0x170000 + i * 0x100;
    }
    for (uint32_t m = 0; m < kMods; ++m) {
        host.owner_names[100 + m] = "hosted:mod-" + std::to_string(m);
        host.advanced_mod_owners.insert(100 + m);
    }

    static std::atomic<uint64_t> name_lookups;
    static std::string (*real_owner_name)(void*, KilnOwner);
    static std::atomic<uint64_t> notes;
    name_lookups = 0;
    notes = 0;
    GameFunctionsEnv env = host.make_env(true);
    real_owner_name = env.owner_name;
    env.owner_name = [](void* c, KilnOwner o) -> std::string {
        ++name_lookups;
        return real_owner_name(c, o);
    };
    env.report_non_advanced_use = [](void*, KilnOwner, std::string_view, std::string_view, uint32_t) { ++notes; };

    GameFunctionsCore core(env, funcs.data(), kFns);
    const KilnGateFunctionsApi* api = core.table();
    auto round = [&] {
        bool ok = true;
        KilnCallFrame frame{};
        for (uint32_t m = 0; m < kMods; ++m)
            for (uint32_t i = 0; i < kFns; ++i) ok = api->call(100 + m, 0x00990500u + i, &frame) == KILN_OK && ok;
        return ok;
    };
    check(round(), "first-use: every mod calls every function");
    std::vector<kiln::gate::game_functions::NonAdvancedUseSummary> summaries;
    (void)core.report_json_string(&summaries);
    check(notes.load() == uint64_t{kMods} * 8 && summaries.size() == kMods &&
              std::all_of(summaries.begin(), summaries.end(), [](const auto& s) { return s.count == kFns - 8; }),
          "first-use: all ten functions per mod accounted for, got " + std::to_string(notes.load()) + " individual");
    const uint64_t after_first = name_lookups.load();
    // Other threads too: what one thread learned holds for all of them.
    std::atomic<bool> all_ok{true};
    std::vector<std::thread> threads;
    for (int t = 0; t < 3; ++t)
        threads.emplace_back([&] {
            for (int r = 0; r < 5; ++r)
                if (!round()) all_ok = false;
        });
    for (auto& t : threads) t.join();
    check(all_ok.load(), "first-use: later rounds succeed");
    check(name_lookups.load() == after_first, "first-use: later calls look up no name and take no lock, got " +
                                                  std::to_string(name_lookups.load() - after_first) + " lookups");
    summaries.clear();
    (void)core.report_json_string(&summaries);
    check(notes.load() == uint64_t{kMods} * 8 && summaries.empty(), "first-use: later calls add no note");
}

void test_non_advanced_use_log_summary() {
    using kiln::gate::game_functions::NonAdvancedUseLog;
    using kiln::gate::game_functions::NonAdvancedUseSummary;
    using kiln::gate::game_functions::format_non_advanced_summary;
    using kiln::gate::game_functions::phase_writes_hooks_map;

    constexpr uint32_t kNonAdvCount = 25;
    constexpr uint32_t kBaseSid = 0x00990600u;
    constexpr uint32_t kAdvSid = 0x009906F0u;

    std::vector<std::string> ids, syms;
    ids.reserve(kNonAdvCount);
    syms.reserve(kNonAdvCount);
    for (uint32_t i = 0; i < kNonAdvCount; ++i) {
        ids.push_back("quiet.f" + std::to_string(i));
        syms.push_back("quiet/F" + std::to_string(i));
    }

    MockHost host;
    host.side = KILN_SIDE_SERVER;
    std::vector<FuncDesc> funcs;
    funcs.reserve(kNonAdvCount + 1);
    for (uint32_t i = 0; i < kNonAdvCount; ++i) {
        const uint32_t stab = (i % 2 == 0) ? KILN_GF_STABILITY_SERVICE : KILN_GF_STABILITY_INTERNAL;
        funcs.push_back({ids[i].c_str(), ids[i].c_str(), syms[i].c_str(), "", kBaseSid + i, KILN_GF_SIDE_BOTH,
                         KILN_GF_THREAD_ANY, stab, KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE, 1u, 0u, KILN_SIG_U64, 8u,
                         false, nullptr, 0u});
        host.symbols[syms[i]] = host.image_base + 0x180000 + i * 0x100;
    }
    funcs.push_back({"quiet.adv", "quiet.adv", "quiet/Adv", "", kAdvSid, KILN_GF_SIDE_BOTH, KILN_GF_THREAD_ANY,
                     KILN_GF_STABILITY_ADVANCED, KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE, 1u, 0u, KILN_SIG_U64, 8u,
                     false, nullptr, 0u});
    host.symbols["quiet/Adv"] = host.image_base + 0x18F000;

    const KilnOwner kService = 10;
    const KilnOwner kModA = 100;
    const KilnOwner kModAReload = 101;
    const KilnOwner kModB = 200;
    const KilnOwner kModExact8 = 300;
    host.owner_names[kService] = "service:kiln-test.dll";
    host.owner_names[kModA] = "mod:alpha";
    host.owner_names[kModAReload] = "mod:alpha";
    host.owner_names[kModB] = "native:beta";
    host.owner_names[kModExact8] = "mod:exact8";
    host.advanced_mod_owners = {kModA, kModAReload, kModB, kModExact8};

    struct Capture {
        std::mutex mu;
        std::vector<std::string> lines;
    };
    Capture cap;
    static Capture* s_cap = nullptr;
    s_cap = &cap;

    GameFunctionsEnv env = host.make_env(true);
    env.report_non_advanced_use = [](void*, KilnOwner, std::string_view who, std::string_view fn, uint32_t st) {
        const char* tier = st == KILN_GF_STABILITY_INTERNAL ? "internal" : "service";
        std::string line = "game_functions: ";
        line += who;
        line += " uses ";
        line += fn;
        line += ", which is ";
        line += tier;
        line += ": it may change in any Kiln release.";
        std::lock_guard l(s_cap->mu);
        s_cap->lines.push_back(std::move(line));
    };

    GameFunctionsCore core(env, funcs.data(), funcs.size());
    const KilnGateFunctionsApi* api = core.table();
    KilnCallFrame frame{};

    // 0. Nothing runs / logs before a mod uses a non-advanced function (idle, ADVANCED, or Kiln service).
    auto drain = [&] {
        std::vector<NonAdvancedUseSummary> batch;
        (void)core.report_json_string(&batch);
        return batch;
    };
    check(drain().empty(), "quiet-uses: idle drain produces no summaries");
    check(api->call(kService, kBaseSid + 0, &frame) == KILN_OK && api->call(kModA, kAdvSid, &frame) == KILN_OK,
          "quiet-uses: service and ADVANCED calls succeed");
    {
        std::lock_guard l(cap.mu);
        check(cap.lines.empty(), "quiet-uses: service and ADVANCED emit no lines");
    }
    check(drain().empty(), "quiet-uses: service and ADVANCED produce no summaries");
    check(!json::parse(core.report_json_string()).contains("nonAdvancedUses"),
          "quiet-uses: report_json omits nonAdvancedUses when no mod used non-advanced functions");

    // Helper: simulates game_functions_service.cpp map_extension() for a hooks.json write or query.
    auto run_map_phase = [&](const char* phase) -> std::vector<std::string> {
        std::vector<NonAdvancedUseSummary> summaries;
        (void)core.report_json_string(phase_writes_hooks_map(phase) ? &summaries : nullptr);
        std::vector<std::string> out;
        for (const auto& s : summaries) out.push_back(format_non_advanced_summary(s.owner_name, s.count));
        return out;
    };

    check(!phase_writes_hooks_map("query") && phase_writes_hooks_map("boot") && phase_writes_hooks_map("world") &&
              phase_writes_hooks_map("change") && phase_writes_hooks_map(nullptr),
          "quiet-uses: query phase skips flush while file-write phases flush");

    // 1. 12 functions of mod A -> 8 individual lines + one summary line with 4 on the next hooks.json write.
    for (uint32_t i = 0; i < 12; ++i) {
        check(api->call(kModA, kBaseSid + i, &frame) == KILN_OK, "quiet-uses: mod A call " + std::to_string(i));
    }
    {
        std::lock_guard l(cap.mu);
        check(cap.lines.size() == 8,
              "quiet-uses: 12 functions of mod A log 8 individual lines, got " + std::to_string(cap.lines.size()));
    }
    check(host.notify_count.load() >= 12, "quiet-uses: non-advanced uses mark hooks.json dirty");
    // A query does not consume the pending burst.
    check(run_map_phase("query").empty(), "quiet-uses: hooks.json query does not emit or consume summaries");
    const auto s1 = run_map_phase("change");
    check(s1.size() == 1 &&
              s1[0] == "game_functions: mod:alpha uses 4 more functions of the game that may change in any Kiln release "
                       "(kiln/state/hooks.json lists them).",
          "quiet-uses: first hooks.json write emits one summary line with 4");
    check(run_map_phase("change").empty(), "quiet-uses: next write with 0 new uses emits nothing");

    // 2. 3 more functions of mod A later -> 0 new individual lines, one summary with 3; hooks.json has all 15.
    for (uint32_t i = 12; i < 15; ++i) {
        check(api->call(kModA, kBaseSid + i, &frame) == KILN_OK, "quiet-uses: mod A later call " + std::to_string(i));
    }
    {
        std::lock_guard l(cap.mu);
        check(cap.lines.size() == 8, "quiet-uses: later uses of mod A emit no individual lines");
    }
    const auto s2 = run_map_phase("change");
    check(s2.size() == 1 &&
              s2[0] == "game_functions: mod:alpha uses 3 more functions of the game that may change in any Kiln release "
                       "(kiln/state/hooks.json lists them).",
          "quiet-uses: later hooks.json write emits delta summary with 3");
    check(run_map_phase("change").empty(), "quiet-uses: no duplicate summary after delta flush");
    {
        const json rep = json::parse(core.report_json_string());
        size_t alpha_rows = 0;
        if (rep.contains("nonAdvancedUses") && rep["nonAdvancedUses"].is_array()) {
            for (const auto& item : rep["nonAdvancedUses"]) {
                if (item.value("mod", "") == "mod:alpha") ++alpha_rows;
            }
        }
        check(alpha_rows == 15,
              "quiet-uses: hooks.json nonAdvancedUses lists all 15 functions of mod A, got " +
                  std::to_string(alpha_rows));
    }

    // 3. A second mod counts independently; a mod with exactly 8 gets 8 lines and no summary.
    for (uint32_t i = 0; i < 10; ++i) {
        check(api->call(kModB, kBaseSid + i, &frame) == KILN_OK, "quiet-uses: mod B call " + std::to_string(i));
    }
    for (uint32_t i = 0; i < 8; ++i) {
        check(api->call(kModExact8, kBaseSid + i, &frame) == KILN_OK,
              "quiet-uses: exact8 call " + std::to_string(i));
    }
    {
        std::lock_guard l(cap.mu);
        check(cap.lines.size() == 8 + 8 + 8,
              "quiet-uses: mod B and exact8 each get their own 8 lines, got " + std::to_string(cap.lines.size()));
    }
    const auto s3 = run_map_phase("change");
    check(s3.size() == 1 &&
              s3[0] == "game_functions: native:beta uses 2 more functions of the game that may change in any Kiln "
                       "release (kiln/state/hooks.json lists them).",
          "quiet-uses: second mod summary is independent and exact8 emits no summary");

    // 4. Unload and reload starts at 0 (without affecting other mods).
    {
        std::lock_guard l(host.mu);
        host.revoked_owners.insert(kModA);
    }
    (void)api->revoke_owner(kModA);
    // Mod B is untouched by mod A retiring.
    check(api->call(kModB, kBaseSid + 10, &frame) == KILN_OK, "quiet-uses: mod B still active after mod A retires");
    const auto s_beta = run_map_phase("change");
    check(s_beta.size() == 1 &&
              s_beta[0] == "game_functions: native:beta uses 1 more functions of the game that may change in any Kiln "
                           "release (kiln/state/hooks.json lists them).",
          "quiet-uses: retiring mod A does not reset mod B");
    // Mod A reloads with a new owner id and uses the same 10 functions again -> starts at 0 (8 lines + summary of 2).
    const size_t before_reload_lines = [&] {
        std::lock_guard l(cap.mu);
        return cap.lines.size();
    }();
    for (uint32_t i = 0; i < 10; ++i) {
        check(api->call(kModAReload, kBaseSid + i, &frame) == KILN_OK,
              "quiet-uses: reloaded mod A call " + std::to_string(i));
    }
    {
        std::lock_guard l(cap.mu);
        check(cap.lines.size() - before_reload_lines == 8,
              "quiet-uses: reloaded mod A starts at 0 and logs 8 individual lines, got " +
                  std::to_string(cap.lines.size() - before_reload_lines));
    }
    const auto s4 = run_map_phase("change");
    check(s4.size() == 1 &&
              s4[0] == "game_functions: mod:alpha uses 2 more functions of the game that may change in any Kiln release "
                       "(kiln/state/hooks.json lists them).",
          "quiet-uses: reloaded mod A summarizes the remaining 2");
    check(json::parse(core.report_json_string())["nonAdvancedUses"].size() == 15 + 11 + 8,
          "quiet-uses: reload preserves the old functions without duplicating rows");

    // Unload BEFORE flush discards pending count so a reloaded instance truly starts at 0.
    {
        NonAdvancedUseLog fresh;
        size_t verbose = 0;
        for (int i = 0; i < 12; ++i)
            if (fresh.note(400, "mod:early-unload", i) == NonAdvancedUseLog::Notice::Individual) ++verbose;
        check(verbose == 8, "quiet-uses: early-unload initial 8 verbose");
        fresh.retire(400);
        size_t after_verbose = 0;
        for (int i = 0; i < 5; ++i)
            if (fresh.note(401, "mod:early-unload", i) == NonAdvancedUseLog::Notice::Individual) ++after_verbose;
        std::vector<NonAdvancedUseSummary> batch;
        fresh.drain_summaries(batch);
        check(after_verbose == 5 && batch.empty(),
              "quiet-uses: retiring before flush resets pending to 0 for reloaded mod");
        check(fresh.note(402, "mod:early-unload", 1) == NonAdvancedUseLog::Notice::Repeat,
              "quiet-uses: simultaneous owners share the same name and first-use set");
        fresh.retire(401);
        check(fresh.note(402, "mod:early-unload", 2) == NonAdvancedUseLog::Notice::Repeat,
              "quiet-uses: only the last retiring owner resets the count");
    }

    // 5. Concurrent hammer across threads (note + drain_summaries + report_json + retire) under TSan.
    {
        constexpr uint32_t kMtMods = 4;
        constexpr uint32_t kMtFns = 20;
        for (uint32_t m = 0; m < kMtMods; ++m) {
            std::lock_guard l(host.mu);
            host.owner_names[500 + m] = "mod:mt-" + std::to_string(m);
            host.advanced_mod_owners.insert(500 + m);
        }
        for (KilnOwner o = 600; o < 606; ++o) {
            host.owner_names[o] = "mod:mt-churn";
            host.advanced_mod_owners.insert(o);
        }
        std::atomic<bool> done{false};
        std::mutex sum_mu;
        std::map<std::string, size_t> drained_totals;
        std::thread writer([&] {
            while (!done.load(std::memory_order_acquire)) {
                const auto batch = drain();
                if (!batch.empty()) {
                    std::lock_guard l(sum_mu);
                    for (const auto& s : batch) drained_totals[s.owner_name] += s.count;
                }
                std::this_thread::yield();
            }
        });
        std::vector<std::thread> workers;
        for (uint32_t t = 0; t < 4; ++t) {
            workers.emplace_back([&, t] {
                KilnCallFrame tf{};
                for (uint32_t i = 0; i < kMtFns; ++i) {
                    const uint32_t fi = (i + t * 5) % kMtFns;
                    for (uint32_t m = 0; m < kMtMods; ++m) {
                        (void)api->call(500 + m, kBaseSid + fi, &tf);
                    }
                }
            });
        }
        std::thread churner([&] {
            for (KilnOwner o = 600; o < 606; ++o) {
                KilnCallFrame tf{};
                for (int i = 0; i < 11; ++i) (void)api->call(o, kBaseSid + i, &tf);
                (void)api->revoke_owner(o);
            }
        });
        for (auto& w : workers) w.join();
        churner.join();
        done.store(true, std::memory_order_release);
        writer.join();
        for (const auto& s : drain()) drained_totals[s.owner_name] += s.count;

        std::map<std::string, size_t> verbose_totals;
        {
            std::lock_guard l(cap.mu);
            for (const auto& line : cap.lines) {
                for (uint32_t m = 0; m < kMtMods; ++m) {
                    const std::string prefix = "game_functions: mod:mt-" + std::to_string(m) + " uses ";
                    if (line.rfind(prefix, 0) == 0) ++verbose_totals["mod:mt-" + std::to_string(m)];
                }
            }
        }
        for (uint32_t m = 0; m < kMtMods; ++m) {
            const std::string name = "mod:mt-" + std::to_string(m);
            check(verbose_totals[name] == 8 && drained_totals[name] == kMtFns - 8,
                  "quiet-uses: mt conservation for " + name + " (verbose=" + std::to_string(verbose_totals[name]) +
                      ", summarized=" + std::to_string(drained_totals[name]) + ")");
        }
    }
    s_cap = nullptr;
}

// ---- wrap(): a raw link the service knows about ----------------------------------------------------------------------

namespace wraps {

constexpr uint32_t kWrapped = 0x00990100u, kBeforeOnly = 0x00990101u, kCallOnly = 0x00990102u, kTapOnly = 0x00990103u,
                   kServerOnly = 0x00990104u, kHeld = 0x00990105u, kMissing = 0x00990106u, kNear = 0x00990107u,
                   kTwin = 0x00990108u, kService = 0x00990109u;

const TapDesc kTaps[] = {{"site", "wrap/Site", "", KILN_GF_TAP_OBSERVE, false, KILN_GF_REG_RAX, 0}};

FuncDesc wrap_desc(const char* id, const char* symbol, uint32_t stable_id, uint32_t modes,
                   uint32_t side = KILN_GF_SIDE_BOTH, const char* capability = "",
                   uint32_t stability = KILN_GF_STABILITY_ADVANCED) {
    return {id,        id,    symbol, capability, stable_id, side, KILN_GF_THREAD_ANY, stability, modes,
            1u,        0u,    KILN_SIG_U64, 8u,   false,     nullptr, 0u};
}

const std::vector<FuncDesc>& catalog() {
    static const std::vector<FuncDesc> funcs = [] {
        constexpr uint32_t all = KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE | KILN_GF_MODE_AFTER |
                                 KILN_GF_MODE_OVERRIDE;
        std::vector<FuncDesc> v{
            wrap_desc("test.wrapped", "wrap/Fn", kWrapped, all),
            wrap_desc("test.wrapBeforeOnly", "wrap/BeforeOnly", kBeforeOnly, KILN_GF_MODE_BEFORE),
            wrap_desc("test.wrapCallOnly", "wrap/CallOnly", kCallOnly, KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE),
            wrap_desc("test.wrapTapOnly", "wrap/TapOnly", kTapOnly, 0),
            wrap_desc("test.wrapServerOnly", "wrap/Server", kServerOnly, all, KILN_GF_SIDE_SERVER),
            wrap_desc("test.wrapHeld", "wrap/Held", kHeld, all, KILN_GF_SIDE_BOTH, "wrap.held"),
            wrap_desc("test.wrapMissing", "wrap/Missing", kMissing, all),
            wrap_desc("test.wrapNear", "wrap/Near", kNear, all),
            wrap_desc("test.wrapTwin", "wrap/Twin", kTwin, all),
            wrap_desc("test.wrapService", "wrap/Service", kService, all, KILN_GF_SIDE_BOTH, "",
                      KILN_GF_STABILITY_SERVICE),
        };
        v[3].taps = kTaps;
        v[3].tap_count = 1;
        return v;
    }();
    return funcs;
}

void symbols(MockHost& h) {
    const uintptr_t b = h.image_base;
    h.symbols = {{"wrap/Fn", b + 0x1000},       {"wrap/BeforeOnly", b + 0x2000}, {"wrap/CallOnly", b + 0x3000},
                 {"wrap/TapOnly", b + 0x4000},  {"wrap/Site", b + 0x4040},       {"wrap/Server", b + 0x5000},
                 {"wrap/Held", b + 0x6000},     {"wrap/Near", b + 0x1002},       {"wrap/Twin", b + 0x1000},
                 {"wrap/Service", b + 0x7000}};
}

// The "wrappers" owners of a function in the report, in the order given; {} when it has no row or no wrapper.
std::vector<std::string> owners(GameFunctionsCore& core, const std::string& id) {
    const auto rep = nlohmann::json::parse(core.report_json_string());
    std::vector<std::string> out;
    for (const auto& f : rep["functions"])
        if (f["id"] == id && f.contains("wrappers"))
            for (const auto& w : f["wrappers"]) out.push_back(w["owner"].get<std::string>());
    return out;
}

uint64_t count_of(GameFunctionsCore& core, const char* key) {
    return nlohmann::json::parse(core.report_json_string())["counts"][key].get<uint64_t>();
}

KilnHookOrder order_at(int32_t priority, uint32_t flags = 0, std::string_view label = {}) {
    KilnHookOrder o{};
    o.size = sizeof(o);
    o.priority = priority;
    o.flags = flags;
    o.label = KilnStr{label.data(), label.size()};
    return o;
}

void* handler(int i) {
    static int slots[64];
    return &slots[i];
}

void test_checks() {
    MockHost host;
    symbols(host);
    host.revoked_owners.insert(9);
    host.features["wrap.held"] = false;
    GameFunctionsCore core(host.make_env(true), catalog().data(), catalog().size());
    const KilnGateFunctionsApi* api = core.table();
    check(api->header.size >= offsetof(KilnGateFunctionsApi, wrap) + sizeof(api->wrap) && api->wrap,
          "wrap: in the table, covered by header.size");

    void* orig = nullptr;
    KilnHandle h = 77;
    check(api->wrap(1, kWrapped, nullptr, nullptr, &orig, &h) == KILN_ERR_INVALID_ARGUMENT && h == 0,
          "wrap: no function -> INVALID_ARGUMENT, *out 0");
    KilnHookOrder small = order_at(0);
    small.size = 8;
    check(api->wrap(1, kWrapped, &small, handler(0), &orig, &h) == KILN_ERR_INVALID_ARGUMENT,
          "wrap: order smaller than its first shape -> INVALID_ARGUMENT");
    check(api->wrap(9, kWrapped, nullptr, handler(0), &orig, &h) == KILN_ERR_REVOKED, "wrap: revoked owner");
    check(api->wrap(1, 0x00990abcu, nullptr, handler(0), &orig, &h) == KILN_ERR_NOT_FOUND, "wrap: unknown id");
    check(api->wrap(1, kCallOnly, nullptr, handler(0), &orig, &h) == KILN_GF_ERR_MODE_DENIED,
          "wrap: call-and-observe entry -> MODE_DENIED");
    check(api->wrap(1, kTapOnly, nullptr, handler(0), &orig, &h) == KILN_GF_ERR_MODE_DENIED,
          "wrap: tap-only (mid-function) entry -> MODE_DENIED");
    check(api->wrap(1, kServerOnly, nullptr, handler(0), &orig, &h) == KILN_GF_ERR_WRONG_SIDE, "wrap: wrong side");
    check(api->wrap(1, kHeld, nullptr, handler(0), &orig, &h) == KILN_ERR_UNAVAILABLE, "wrap: capability held");
    check(api->wrap(1, kMissing, nullptr, handler(0), &orig, &h) == KILN_ERR_UNAVAILABLE, "wrap: unresolved");
    host.wrap_install_rc = KILN_ERR_INTERNAL;
    check(api->wrap(1, kWrapped, nullptr, handler(0), &orig, &h) == KILN_ERR_INTERNAL && h == 0,
          "wrap: kiln.hooks' refusal is the answer");
    host.wrap_install_rc = KILN_OK;
    check(orig == nullptr && host.live_wrap_links() == 0 && count_of(core, "wrappers") == 0 &&
              owners(core, "test.wrapped").empty(),
          "wrap: a refused wrap leaves no link and no row");
    check(api->wrap(1, kBeforeOnly, nullptr, handler(0), &orig, &h) == KILN_OK && h != 0,
          "wrap: an entry with BEFORE alone takes a wrapper");
}

void test_rows_and_removal() {
    MockHost host;
    symbols(host);
    host.owner_names = {{11, "native.alpha"}, {12, "native.beta"}, {13, "native.gamma"}};
    host.advanced_mod_owners = {11, 12, 13};
    GameFunctionsCore core(host.make_env(true), catalog().data(), catalog().size());
    const KilnGateFunctionsApi* api = core.table();
    const int notified = host.notify_count.load();

    void* orig_a = nullptr;
    void* orig_b = nullptr;
    KilnHandle ha = 0, hb = 0, hc = 0;
    const KilnHookOrder high = order_at(2, 0, "alpha/draw");
    const KilnHookOrder low = order_at(1, KILN_HOOK_NEWEST_FIRST);
    check(api->wrap(12, kWrapped, &low, handler(1), &orig_b, &hb) == KILN_OK, "wrap: second owner, priority 1");
    check(api->wrap(11, kWrapped, &high, handler(0), &orig_a, &ha) == KILN_OK, "wrap: first owner, priority 2");
    check(orig_a == reinterpret_cast<void*>(host.image_base + 0x1000 + 0x20000000ull) && orig_b == orig_a,
          "wrap: *original is what the chain handed out");
    check(ha != 0 && hb != 0 && ha != hb && host.notify_count.load() == notified + 2, "wrap: handles and notify");
    check(host.wrap_links[0].label == "test.wrapped" && host.wrap_links[0].newest_first &&
              host.wrap_links[0].priority == 1 && host.wrap_links[1].label == "alpha/draw",
          "wrap: order passed on; an empty label becomes the function id");
    check(owners(core, "test.wrapped") == std::vector<std::string>{"native.alpha", "native.beta"},
          "wrap: rows in the order they run");
    check(count_of(core, "wrappers") == 2 && count_of(core, "subscribers") == 0 && count_of(core, "hooked") == 0 &&
              count_of(core, "conflicts") == 0,
          "wrap: counted apart, no subscriber, no hook of the service, no conflict");
    check(api->state(kWrapped) == KILN_GF_STATE_RESOLVED && host.entry_hook_installs == 0,
          "wrap: places no link of the service");

    // Two OVERRIDEs below the wrappers: the service reports them as it always does; wrappers are no part of it.
    KilnGameFuncSubDesc d{};
    d.size = sizeof(d);
    d.func_id = kWrapped;
    d.phase = KILN_GF_PHASE_OVERRIDE;
    const KilnGameFuncFn pass = [](KilnGameFuncCall*, void*) {};
    KilnHandle o1 = 0, o2 = 0;
    check(api->subscribe(12, &d, pass, nullptr, &o1) == KILN_OK && count_of(core, "conflicts") == 0,
          "wrap: one override below two wrappers is no conflict");
    check(api->subscribe(13, &d, pass, nullptr, &o2) == KILN_OK && count_of(core, "conflicts") == 1 &&
              count_of(core, "wrappers") == 2 && count_of(core, "subscribers") == 2,
          "wrap: two overrides conflict as before, the wrappers stay");
    check(host.entry_hook_installs == 1 && api->state(kWrapped) == KILN_GF_STATE_HOOKED,
          "wrap: the service's own link is placed by the first subscription");

    const int removes = host.wrap_removes;
    check(api->unsubscribe(ha) == KILN_OK && host.wrap_removes == removes + 1, "wrap: unsubscribe takes the link out");
    check(api->unsubscribe(ha) == KILN_ERR_NOT_FOUND && host.wrap_removes == removes + 1,
          "wrap: the handle is dead afterwards");
    check(owners(core, "test.wrapped") == std::vector<std::string>{"native.beta"} && count_of(core, "wrappers") == 1 &&
              count_of(core, "subscribers") == 2,
          "wrap: the other wrapper and the subscribers stay");

    check(api->wrap(12, kBeforeOnly, nullptr, handler(2), nullptr, &hc) == KILN_OK, "wrap: NULL original is allowed");
    check(api->revoke_owner(12) == 3, "wrap: revoke_owner counts wrappers and subscriptions");
    check(host.live_wrap_links() == 0 && count_of(core, "wrappers") == 0 && count_of(core, "subscribers") == 1,
          "wrap: the owner's wrappers are gone, the other owner's subscription stays");
    check(api->unsubscribe(hb) == KILN_ERR_NOT_FOUND && api->unsubscribe(hc) == KILN_ERR_NOT_FOUND,
          "wrap: revoked handles are dead");

    // First use of a non-advanced entry by a mod is noted, as for a subscription.
    check(api->wrap(11, kService, nullptr, handler(3), &orig_a, &ha) == KILN_OK, "wrap: a service-tier entry");
    const auto rep = nlohmann::json::parse(core.report_json_string());
    check(rep.contains("nonAdvancedUses") && rep["nonAdvancedUses"].size() == 1 &&
              rep["nonAdvancedUses"][0]["function"] == "test.wrapService",
          "wrap: recorded in nonAdvancedUses");
}

void test_replacement_and_outside_removal() {
    MockHost host;
    symbols(host);
    host.owner_names = {{21, "native.one"}, {22, "native.two"}};
    GameFunctionsCore core(host.make_env(true), catalog().data(), catalog().size());
    const KilnGateFunctionsApi* api = core.table();
    void* orig = nullptr;
    KilnHandle first = 0, second = 0, twin = 0;

    check(api->wrap(21, kWrapped, nullptr, handler(0), &orig, &first) == KILN_OK, "replace: first");
    check(api->wrap(21, kWrapped, nullptr, handler(0), &orig, &second) == KILN_OK && second != first,
          "replace: the same fn again");
    check(count_of(core, "wrappers") == 1 && host.live_wrap_links() == 1 &&
              api->unsubscribe(first) == KILN_ERR_NOT_FOUND && host.live_wrap_links() == 1,
          "replace: one row, the earlier handle is dead and takes nothing with it");
    // The twin entry names the same address: the same fn there replaces the link too (one chain per address).
    check(api->wrap(22, kTwin, nullptr, handler(0), &orig, &twin) == KILN_OK, "replace: through the twin entry");
    check(owners(core, "test.wrapped").empty() && owners(core, "test.wrapTwin") == std::vector<std::string>{"native.two"} &&
              api->unsubscribe(second) == KILN_ERR_NOT_FOUND,
          "replace: the row moved to the twin, the replaced handle is dead");

    // Taken out behind the service's back (kiln.hooks revoke_owner, or raw_detour with the same fn).
    {
        std::lock_guard l(host.mu);
        for (auto& w : host.wrap_links) w.live = false;
    }
    check(count_of(core, "wrappers") == 0 && owners(core, "test.wrapTwin").empty(),
          "outside: a link kiln.hooks no longer has is not reported");
    host.wrap_chain_known = false;
    check(count_of(core, "wrappers") == 1, "outside: with no order to ask, the record is reported");
    host.wrap_chain_known = true;
    check(api->unsubscribe(twin) == KILN_OK && api->unsubscribe(twin) == KILN_ERR_NOT_FOUND,
          "outside: its handle still unsubscribes, once");
}

void test_owner_ends_during_wrap() {
    MockHost host;
    symbols(host);
    GameFunctionsCore core(host.make_env(true), catalog().data(), catalog().size());
    const KilnGateFunctionsApi* api = core.table();
    host.during_wrap_install = [&] {
        {
            std::lock_guard l(host.mu);
            host.revoked_owners.insert(31);
        }
        (void)api->revoke_owner(31);  // the retiring observer: it cannot see a record that is not there yet
    };
    void* orig = nullptr;
    KilnHandle h = 0;
    check(api->wrap(31, kWrapped, nullptr, handler(0), &orig, &h) == KILN_ERR_REVOKED && h == 0,
          "race: the owner ended while the link was placed -> REVOKED");
    check(host.live_wrap_links() == 0 && count_of(core, "wrappers") == 0 && orig != nullptr,
          "race: the link is taken out again (and *original stays good)");

    // Removing holds no lock of the service: the host can come back in from inside remove_wrap.
    host.during_wrap_install = {};
    check(api->wrap(32, kWrapped, nullptr, handler(1), &orig, &h) == KILN_OK, "locks: wrap");
    KilnHandle inner = 0;
    host.during_wrap_remove = [&] {
        host.during_wrap_remove = {};
        check(api->wrap(33, kBeforeOnly, nullptr, handler(2), &orig, &inner) == KILN_OK,
              "locks: wrap() from inside a removal (install_mu and mu are free)");
        (void)core.report_json_string();
    };
    check(api->unsubscribe(h) == KILN_OK && inner != 0, "locks: unsubscribe returns");
    check(api->revoke_owner(33) == 1 && host.live_wrap_links() == 0, "locks: and revoke_owner");
}

void test_overlap() {
    void* orig = nullptr;
    KilnHandle h = 0;
    KilnGameFuncSubDesc d{};
    d.size = sizeof(d);
    d.phase = KILN_GF_PHASE_BEFORE;
    const KilnGameFuncFn pass = [](KilnGameFuncCall*, void*) {};
    {
        MockHost host;
        symbols(host);
        GameFunctionsCore core(host.make_env(true), catalog().data(), catalog().size());
        const KilnGateFunctionsApi* api = core.table();
        check(api->wrap(41, kWrapped, nullptr, handler(0), &orig, &h) == KILN_OK, "overlap: wrap first");
        d.func_id = kNear;
        check(api->subscribe(42, &d, pass, nullptr, nullptr) == KILN_ERR_UNAVAILABLE &&
                  api->wrap(42, kNear, nullptr, handler(1), &orig, nullptr) == KILN_ERR_UNAVAILABLE,
              "overlap: two bytes further on, neither a subscription nor a wrapper is placed");
        check(api->unsubscribe(h) == KILN_OK && api->subscribe(42, &d, pass, nullptr, nullptr) == KILN_ERR_UNAVAILABLE,
              "overlap: the detour stays when the wrapper goes, so the refusal does too");
    }
    {
        MockHost host;
        symbols(host);
        GameFunctionsCore core(host.make_env(true), catalog().data(), catalog().size());
        const KilnGateFunctionsApi* api = core.table();
        d.func_id = kNear;
        check(api->subscribe(42, &d, pass, nullptr, nullptr) == KILN_OK, "overlap: subscription first");
        check(api->wrap(41, kWrapped, nullptr, handler(0), &orig, &h) == KILN_ERR_UNAVAILABLE &&
                  host.live_wrap_links() == 0,
              "overlap: a wrapper is refused over it");
    }
}

// TSan's part: wrap, unsubscribe, revoke_owner, report, subscribe and call at once.
void test_threads() {
    MockHost host;
    symbols(host);
    GameFunctionsCore core(host.make_env(true), catalog().data(), catalog().size());
    const KilnGateFunctionsApi* api = core.table();
    std::atomic<bool> stop{false};
    std::vector<std::thread> threads;
    for (int t = 0; t < 4; ++t) {
        threads.emplace_back([&, t] {
            for (int i = 0; i < 300; ++i) {
                void* orig = nullptr;
                KilnHandle h = 0;
                const KilnOwner owner = 50 + static_cast<KilnOwner>(t % 2);
                const uint32_t id = (i % 3) == 0 ? kTwin : kWrapped;
                if (api->wrap(owner, id, nullptr, handler(t * 4 + i % 3), &orig, &h) != KILN_OK || h == 0)
                    check(false, "threads: wrap failed");
                if (i % 2) (void)api->unsubscribe(h);
            }
        });
    }
    threads.emplace_back([&] {
        while (!stop.load()) {
            (void)api->revoke_owner(50);
            (void)core.report_json_string();
        }
    });
    threads.emplace_back([&] {
        KilnGameFuncSubDesc d{};
        d.size = sizeof(d);
        d.func_id = kWrapped;
        d.phase = KILN_GF_PHASE_BEFORE;
        while (!stop.load()) {
            KilnHandle h = 0;
            if (api->subscribe(60, &d, [](KilnGameFuncCall*, void*) {}, nullptr, &h) == KILN_OK) {
                KilnCallFrame f{};
                (void)api->call(60, kWrapped, &f);
                (void)api->unsubscribe(h);
            }
        }
    });
    for (int t = 0; t < 4; ++t) threads[static_cast<size_t>(t)].join();
    stop.store(true);
    threads[4].join();
    threads[5].join();
    (void)api->revoke_owner(50);
    (void)api->revoke_owner(51);
    check(count_of(core, "wrappers") == 0 && host.live_wrap_links() == 0,
          "threads: every wrapper gone after both owners ended");
}

void run() {
    test_checks();
    test_rows_and_removal();
    test_replacement_and_outside_removal();
    test_owner_ends_during_wrap();
    test_overlap();
    test_threads();
}

}  // namespace wraps

// ---- wrap_call(): a named call of the game, as the service keeps it --------------------------------------------------
// The chain on the call itself (bytes, threads, taps) is hooks_v2_test's; here a stand-in for kiln.hooks takes the link.

namespace calls {

constexpr uint32_t kAround = 0x00990200u, kTarget = 0x00990201u, kGone = 0x00990202u;

const CallDesc kCalls[] = {
    {"first", "Around: First", "calls/First", "", kTarget, KILN_GF_SIDE_BOTH},
    {"next", "Around: Next", "calls/Next", "", kTarget, KILN_GF_SIDE_BOTH},
    {"serverOnly", "Around: Server", "calls/Server", "", kTarget, KILN_GF_SIDE_SERVER},
    {"held", "Around: Held", "calls/Held", "calls.held", kTarget, KILN_GF_SIDE_BOTH},
    {"lost", "Around: Lost", "calls/Lost", "", kTarget, KILN_GF_SIDE_BOTH},
    {"noCallee", "Around: No Callee", "calls/NoCallee", "", kGone, KILN_GF_SIDE_BOTH},
    {"moved", "Around: Moved", "calls/Moved", "", kTarget, KILN_GF_SIDE_BOTH},  // found, but in another function
};
const CallDesc kGoneCalls[] = {{"inside", "Gone: Inside", "calls/InGone", "", kTarget, KILN_GF_SIDE_BOTH}};

const std::vector<FuncDesc>& catalog() {
    static const std::vector<FuncDesc> funcs = [] {
        std::vector<FuncDesc> v{
            wraps::wrap_desc("test.around", "calls/Around", kAround, 0),  // no modes: its calls only
            wraps::wrap_desc("test.target", "calls/Target", kTarget, 0),  // the callee's modes limit nothing
            wraps::wrap_desc("test.gone", "calls/Gone", kGone, 0),        // never found
        };
        v[0].calls = kCalls;
        v[0].call_count = static_cast<uint32_t>(std::size(kCalls));
        v[2].calls = kGoneCalls;
        v[2].call_count = 1;
        return v;
    }();
    return funcs;
}

void symbols(MockHost& h) {
    const uintptr_t b = h.image_base;
    h.symbols = {{"calls/Around", b + 0x1000}, {"calls/Target", b + 0x2000},   {"calls/First", b + 0x1010},
                 {"calls/Next", b + 0x1020},   {"calls/Server", b + 0x1030},   {"calls/Held", b + 0x1040},
                 {"calls/NoCallee", b + 0x1050}, {"calls/Moved", b + 0x2010}, {"calls/InGone", b + 0x3010}};
}

KilnStr str(std::string_view s) { return KilnStr{s.data(), s.size()}; }

KilnResult wrap(const KilnGateFunctionsApi* api, KilnOwner owner, std::string_view name, const KilnHookOrder* order,
                void* fn, void** original = nullptr, KilnHandle* out = nullptr) {
    return api->wrap_call(owner, str(name), order, fn, original, out);
}

KilnGameCallPointInfo info_of(const KilnGateFunctionsApi* api, std::string_view name) {
    KilnGameCallPointInfo i{};
    i.size = sizeof(i);
    check(api->find_call(str(name), &i) == KILN_OK, "calls: find_call " + std::string(name));
    return i;
}

std::vector<std::string> on(const KilnGateFunctionsApi* api, std::string_view name) {
    std::vector<std::string> out;
    for (uint32_t i = 0;; ++i) {
        KilnGameCallPointLink l{};
        l.size = sizeof(l);
        if (api->call_link(str(name), i, &l) != KILN_OK) break;
        out.emplace_back(l.owner);
    }
    return out;
}

nlohmann::json point_of(GameFunctionsCore& core, const std::string& name) {
    const auto rep = nlohmann::json::parse(core.report_json_string());
    for (const auto& f : rep["functions"])
        if (f.contains("callPoints"))
            for (const auto& c : f["callPoints"])
                if (c["name"] == name) return c;
    return nullptr;
}

void test_reads_while_nobody_wraps() {
    MockHost host;
    symbols(host);
    host.features["calls.held"] = false;
    GameFunctionsCore core(host.make_env(true), catalog().data(), catalog().size());
    const KilnGateFunctionsApi* api = core.table();
    check(api->header.size >= offsetof(KilnGateFunctionsApi, call_link) + sizeof(api->call_link) && api->wrap_call &&
              api->find_call && api->call_at && api->call_link,
          "calls: in the table, covered by header.size");

    const KilnGameCallPointInfo first = info_of(api, "test.around#first");
    check(first.available == 1 && first.wrappers == 0 && first.func_id == kAround && first.call_index == 0 &&
              first.callee_id == kTarget && std::string(first.display_name) == "Around: First" &&
              std::string(first.callee) == "test.target" && first.reason[0] == '\0',
          "calls: what a name is");
    check(std::string(first.symbol) == "calls/First" && first.size == sizeof(KilnGameCallPointInfo), "calls: its symbol");
    // a caller built before 1.0 passes the size without symbol: it gets what it knows and nothing past it
    constexpr uint32_t kOldSize = 592;
    KilnGameCallPointInfo old;
    std::memset(&old, 0x5A, sizeof old);
    old.size = kOldSize;
    check(api->find_call(str("test.around#first"), &old) == KILN_OK && old.size == kOldSize &&
              std::string(old.name) == "test.around#first" && old.reason[0] == '\0' && old.symbol[0] == 0x5A &&
              old.symbol[95] == 0x5A,
          "calls: the older size is answered without the symbol");
    old.size = kOldSize - 1;
    check(api->find_call(str("test.around#first"), &old) == KILN_ERR_INVALID_ARGUMENT &&
              api->call_at(kAround, 0, &old) == KILN_ERR_INVALID_ARGUMENT,
          "calls: shorter than that is refused");
    KilnGameCallPointInfo at{};
    at.size = sizeof(at);
    check(api->call_at(kAround, 1, &at) == KILN_OK && std::string(at.name) == "test.around#next" && at.call_index == 1,
          "calls: call_at counts from 0 inside the function");
    check(api->call_at(kAround, 7, &at) == KILN_ERR_NOT_FOUND && api->call_at(kTarget, 0, &at) == KILN_ERR_NOT_FOUND &&
              api->call_at(0x00990abcu, 0, &at) == KILN_ERR_NOT_FOUND,
          "calls: past the last one, a function without calls, an unknown function");

    const auto reason = [&](const char* name) {
        const KilnGameCallPointInfo i = info_of(api, name);
        check(i.available == 0, std::string("calls: not available: ") + name);
        return std::string(i.reason);
    };
    check(reason("test.around#serverOnly").find("not listed for the client") != std::string::npos, "calls: wrong side");
    check(reason("test.around#held").find("calls.held") != std::string::npos, "calls: capability off");
    check(reason("test.around#lost").find("not found") != std::string::npos, "calls: the call's own name unresolved");
    check(reason("test.around#noCallee").find("test.gone") != std::string::npos, "calls: the callee unresolved");
    check(reason("test.around#moved").find("not inside test.around") != std::string::npos,
          "calls: a place in another function is never the named call");
    check(reason("test.gone#inside").find("test.gone, the function the call is in, was not found") != std::string::npos,
          "calls: the function around it unresolved");

    check(on(api, "test.around#first").empty() && host.wrap_links.empty() && point_of(core, "test.around#first").is_null(),
          "calls: reading places nothing and reports nothing");
}

void test_errors() {
    MockHost host;
    symbols(host);
    host.features["calls.held"] = false;
    host.revoked_owners.insert(9);
    host.owner_names = {{61, "native.one"}};
    GameFunctionsCore core(host.make_env(true), catalog().data(), catalog().size());
    const KilnGateFunctionsApi* api = core.table();
    void* orig = nullptr;
    KilnHandle h = 77;
    check(wrap(api, 1, "test.around#first", nullptr, nullptr, &orig, &h) == KILN_ERR_INVALID_ARGUMENT && h == 0,
          "calls: no function");
    check(wrap(api, 1, "test.around", nullptr, wraps::handler(0)) == KILN_ERR_INVALID_ARGUMENT, "calls: no '#' in the name");
    check(wrap(api, 9, "test.around#first", nullptr, wraps::handler(0)) == KILN_ERR_REVOKED, "calls: revoked owner");
    check(wrap(api, 1, "test.nothing#first", nullptr, wraps::handler(0)) == KILN_ERR_NOT_FOUND, "calls: unknown function");
    check(wrap(api, 1, "test.around#third", nullptr, wraps::handler(0)) == KILN_ERR_NOT_FOUND, "calls: unknown call");
    check(wrap(api, 1, "test.target#first", nullptr, wraps::handler(0)) == KILN_ERR_NOT_FOUND,
          "calls: a function without calls");
    check(wrap(api, 1, "test.around#serverOnly", nullptr, wraps::handler(0)) == KILN_GF_ERR_WRONG_SIDE, "calls: wrong side");
    check(wrap(api, 1, "test.around#held", nullptr, wraps::handler(0)) == KILN_ERR_UNAVAILABLE &&
              wrap(api, 1, "test.around#lost", nullptr, wraps::handler(0)) == KILN_ERR_UNAVAILABLE &&
              wrap(api, 1, "test.around#noCallee", nullptr, wraps::handler(0)) == KILN_ERR_UNAVAILABLE &&
              wrap(api, 1, "test.around#moved", nullptr, wraps::handler(0)) == KILN_ERR_UNAVAILABLE &&
              host.wrap_links.empty(),
          "calls: nothing is asked of kiln.hooks for a call that is off");
    const int notified = host.notify_count.load();
    check(host.call_log.size() == 4 && host.call_log[3].rfind("test.around#moved|", 0) == 0 &&
              host.call_log[3].find("not inside test.around") != std::string::npos,
          "calls: one log line for each");
    check(wrap(api, 1, "test.around#moved", nullptr, wraps::handler(0)) == KILN_ERR_UNAVAILABLE &&
              host.call_log.size() == 4 && host.notify_count.load() == notified,
          "calls: asked again: no second line");

    // kiln.hooks' refusal (the bytes are not a call to that function any more) is the answer and stays readable.
    host.call_refusal = "another mod or loader changed the call (it goes to other.dll+0x10)";
    check(wrap(api, 61, "test.around#first", nullptr, wraps::handler(0), &orig, &h) == KILN_ERR_UNAVAILABLE && h == 0 &&
              orig == nullptr && host.live_wrap_links() == 0,
          "calls: refused by kiln.hooks, nothing placed");
    const KilnGameCallPointInfo i = info_of(api, "test.around#first");
    check(i.available == 0 && std::string(i.reason) == host.call_refusal, "calls: find_call says why");
    const auto point = point_of(core, "test.around#first");
    check(!point.is_null() && point["available"] == false && point["refused"][0]["mod"] == "native.one" &&
              point["refused"][0]["reason"] == host.call_refusal,
          "calls: the report names the refused mod and the reason");
    const auto rep = nlohmann::json::parse(core.report_json_string());
    bool listed = false;
    for (const auto& c : rep["conflicts"])
        if (c["kind"] == "call" && c["call"] == "test.around#first") listed = c["losers"][0]["owner"] == "native.one";
    check(listed, "calls: and the conflict report");
    host.call_refusal.clear();
    check(wrap(api, 61, "test.around#first", nullptr, wraps::handler(0)) == KILN_OK &&
              !point_of(core, "test.around#first").contains("refused"),
          "calls: once it works the refusal is gone");
    check(host.call_log.size() == 4, "calls: kiln.hooks logs its own refusals");

    // a mod that goes takes its refusals along
    check(!point_of(core, "test.around#moved").is_null(), "calls: refused, so in the report");
    const int before = host.notify_count.load();
    check(api->revoke_owner(1) == 0 && point_of(core, "test.around#moved").is_null() &&
              nlohmann::json::parse(core.report_json_string())["conflicts"].empty() && host.notify_count.load() == before + 1,
          "calls: until the mod is unloaded");
}

void test_order_and_removal() {
    MockHost host;
    symbols(host);
    host.owner_names = {{71, "native.alpha"}, {72, "native.beta"}, {73, "native.gamma"}};
    GameFunctionsCore core(host.make_env(true), catalog().data(), catalog().size());
    const KilnGateFunctionsApi* api = core.table();
    void* orig = nullptr;
    KilnHandle ha = 0, hb = 0, hc = 0;
    const KilnHookOrder high = wraps::order_at(3, 0, "alpha/first");
    const KilnHookOrder mid = wraps::order_at(2);
    const KilnHookOrder low = wraps::order_at(1);
    check(wrap(api, 72, "test.around#first", &mid, wraps::handler(1), &orig, &hb) == KILN_OK &&
              wrap(api, 73, "test.around#first", &low, wraps::handler(2), &orig, &hc) == KILN_OK &&
              wrap(api, 71, "test.around#first", &high, wraps::handler(0), &orig, &ha) == KILN_OK,
          "calls: three owners");
    check(orig == reinterpret_cast<void*>(host.image_base + 0x2000 + 0x30000000ull),
          "calls: *original is what the chain handed out, built to the callee");
    check(on(api, "test.around#first") == std::vector<std::string>{"native.alpha", "native.beta", "native.gamma"},
          "calls: call_link in the order they run");
    check(info_of(api, "test.around#first").wrappers == 3 && info_of(api, "test.around#next").wrappers == 0 &&
              wraps::count_of(core, "wrappers") == 3 && wraps::owners(core, "test.around").empty(),
          "calls: counted on the call, not on the function");
    const auto point = point_of(core, "test.around#first");
    check(!point.is_null() && point["callee"] == "test.target" && point["wrappers"].size() == 3 &&
              point["wrappers"][0]["label"] == "alpha/first" && point["wrappers"][1]["label"] == "test.around#first",
          "calls: the report; an empty label becomes the name");

    KilnHandle again = 0;
    check(wrap(api, 72, "test.around#first", &mid, wraps::handler(1), &orig, &again) == KILN_OK && again != hb &&
              info_of(api, "test.around#first").wrappers == 3 && api->unsubscribe(hb) == KILN_ERR_NOT_FOUND,
          "calls: the same fn again replaces its link");
    KilnHandle other = 0;
    check(wrap(api, 72, "test.around#next", &mid, wraps::handler(1), &orig, &other) == KILN_OK &&
              info_of(api, "test.around#first").wrappers == 3 && info_of(api, "test.around#next").wrappers == 1,
          "calls: the same fn on another call is its own link");
    check(api->unsubscribe(ha) == KILN_OK && api->unsubscribe(ha) == KILN_ERR_NOT_FOUND &&
              on(api, "test.around#first") == std::vector<std::string>{"native.beta", "native.gamma"},
          "calls: unsubscribe takes one out");
    check(api->revoke_owner(72) == 2 && on(api, "test.around#next").empty() &&
              on(api, "test.around#first") == std::vector<std::string>{"native.gamma"},
          "calls: an owner's unload takes its links out");
    check(api->unsubscribe(hc) == KILN_OK && host.live_wrap_links() == 0 && wraps::count_of(core, "wrappers") == 0 &&
              point_of(core, "test.around#first").is_null(),
          "calls: nothing left");

    host.during_wrap_install = [&] {
        {
            std::lock_guard l(host.mu);
            host.revoked_owners.insert(73);
        }
        (void)api->revoke_owner(73);
    };
    KilnHandle late = 0;
    check(wrap(api, 73, "test.around#first", nullptr, wraps::handler(2), &orig, &late) == KILN_ERR_REVOKED && late == 0 &&
              host.live_wrap_links() == 0 && info_of(api, "test.around#first").wrappers == 0,
          "calls: an owner that ends while its link is placed keeps none");
}

void run() {
    test_reads_while_nobody_wraps();
    test_errors();
    test_order_and_removal();
}

}  // namespace calls

int main() {
    test_single_hook_multiplexing_and_order();
    test_engine_boundary_order();
    test_cancel_semantics();
    test_override_and_conflicts();
    test_taps_and_write_mask();
    test_call_and_validation();
    test_prepare_call_guard_contract();
    test_destroy_user_and_tsan();
    test_resolve_address();
    test_compat_overlaps_game_function();
    test_generated_bindings_e2e();
    test_render_stage_effects();
    test_reentrancy_fault_recovery_and_edge_cases();
    test_after_unwind_safety();
    test_call_ex_bypass_and_downstream();
    test_modify_event_dirty_bit_writeback();
    test_unsubscribe_while_in_flight();
    test_fault_disables_owner_pairs();
    test_link_order_and_aliases();
    test_input_observed_order();
    test_cancel_reach_and_unwinding();
    test_on_disabled();
    test_state_and_tap_state();
    test_continuation_caller_and_patch_len();
    test_generated_on_disabled();
    test_subscriber_timing_accounts();
    test_epoch_cached_capabilities();
    test_flat_lut_and_sparse_ids();
    test_ebr_unwind_safety_and_reached_by_cancel_fix();
    test_ebr_unwind_observe_only_and_empty();
    test_unwind_after_only_and_before_after_only();
    test_address_prepare_call_and_note_fault();
    test_tap_typed_isolated_and_before_only_fast_path();
    test_asymmetric_ebr_mt_hammer();
    test_old_table_prefixes_and_descriptor_sizes();
    test_negative_resolve_cache();
    test_no_caller_flag_skips_lookup();
    test_sampled_timing_and_fast_paths();
    test_open_stability_tiers_and_first_use_logging();
    test_first_use_note_stays_off_the_hot_path();
    test_non_advanced_use_log_summary();
    wraps::run();
    calls::run();
    // The seq_cst path (Wine/Proton, TSan, no membarrier) under the same hammer; quiescent here, as the seam requires.
    GameFunctionsCore::ebr_force_symmetric_for_test();
    check(!GameFunctionsCore::ebr_asymmetric(), "ebr: forced onto the seq_cst path");
    test_asymmetric_ebr_mt_hammer();

    const int passed = g_pass.load();
    const int failed = g_fail.load();
    std::printf("gate-functions-test: %d passed, %d failed\n", passed, failed);
    return failed ? 1 : 0;
}
