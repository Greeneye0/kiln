// SPDX-License-Identifier: MIT
// Host-test helper wiring the real kiln::gate::GameFunctionsCore into native/services/npcai/tests/.
#pragma once

#include <atomic>
#include <cstdint>
#include <functional>
#include <map>
#include <memory>
#include <set>
#include <string>
#include <string_view>

#include "game_functions/common.g.h"
#include "services/game_functions_core.h"

namespace kiln_npcai_test {

struct GfHost {
    uint32_t side = KILN_SIDE_SERVER;
    std::map<std::string, uintptr_t> symbols;
    std::set<std::string> features_off;  // capabilities held or unsupported (kiln.gate.functions' feature_on says no)
    std::function<void(uintptr_t)> on_install;

    std::atomic<bool> fail_all{false};
    std::atomic<uintptr_t> fail_target{0};
    std::atomic<int> subscribes{0};
    std::atomic<int> unsubscribes{0};
    std::atomic<int> refusals{0};  // installs refused (fail_all, fail_target)
    std::atomic<uint64_t> next_hook{1};

    std::unique_ptr<kiln::gate::GameFunctionsCore> core;
    KilnGateFunctionsApi wrapped{};

    static inline GfHost* s_active = nullptr;

    static bool resolve_cb(void* ctx, std::string_view name, uintptr_t* out) {
        auto* self = static_cast<GfHost*>(ctx);
        const auto it = self->symbols.find(std::string(name));
        if (it == self->symbols.end() || !it->second) return false;
        *out = it->second;
        return true;
    }

    static bool feature_cb(void* ctx, std::string_view name) {
        return !static_cast<GfHost*>(ctx)->features_off.count(std::string(name));
    }

    static KilnResult install_entry_cb(void* ctx, uint32_t, uintptr_t target, uint32_t, uint32_t, bool, KilnTypedFn,
                                       void*, KilnHandle* out) {
        auto* self = static_cast<GfHost*>(ctx);
        const uintptr_t ft = self->fail_target.load(std::memory_order_relaxed);
        if (self->fail_all.load(std::memory_order_relaxed) || (ft && target == ft) || !target) {
            self->refusals.fetch_add(1, std::memory_order_relaxed);
            return KILN_ERR_UNAVAILABLE;
        }
        if (self->on_install) self->on_install(target);
        if (out) *out = self->next_hook.fetch_add(1, std::memory_order_relaxed);
        return KILN_OK;
    }

    // Mid-function taps count apart: tap_installs, and tap_fail refuses them. tap() runs the last one as the game's code
    // does, and caller_lookups counts how often a call had to find out who called the function.
    std::atomic<int> tap_installs{0};
    std::atomic<bool> tap_fail{false};
    std::atomic<int> caller_lookups{0};
    KilnMidFn tap_fn = nullptr;
    void* tap_user = nullptr;
    void tap(KilnRegisters& regs) const { tap_fn(&regs, tap_user); }
    static uintptr_t caller_cb(void* ctx, KilnHandle) {
        static_cast<GfHost*>(ctx)->caller_lookups.fetch_add(1);
        return 0;
    }
    static KilnResult install_tap_cb(void* ctx, uint32_t, uint32_t, uintptr_t target, bool, KilnMidFn fn, void* user, KilnHandle* out) {
        auto* self = static_cast<GfHost*>(ctx);
        if (self->tap_fail.load() || !target) return KILN_ERR_UNAVAILABLE;
        self->tap_installs.fetch_add(1);
        self->tap_fn = fn, self->tap_user = user;
        if (out) *out = self->next_hook.fetch_add(1, std::memory_order_relaxed);
        return KILN_OK;
    }

    static KilnResult KILN_CALL wrap_subscribe(KilnOwner owner, const KilnGameFuncSubDesc* sub, KilnGameFuncFn fn,
                                               void* user, KilnHandle* out) {
        const KilnResult rc = s_active->core->table()->subscribe(owner, sub, fn, user, out);
        if (rc == KILN_OK) s_active->subscribes.fetch_add(1, std::memory_order_relaxed);
        return rc;
    }

    static KilnResult KILN_CALL wrap_unsubscribe(KilnHandle handle) {
        const KilnResult rc = s_active->core->table()->unsubscribe(handle);
        if (rc == KILN_OK) s_active->unsubscribes.fetch_add(1, std::memory_order_relaxed);
        return rc;
    }

    void rebuild() {
        kiln::gate::GameFunctionsEnv env{};
        env.side = side;
        env.resolve_symbol = &resolve_cb;
        env.feature_on = &feature_cb;
        env.install_entry_hook = &install_entry_cb;
        env.install_tap_hook = &install_tap_cb;
        env.caller_of = &caller_cb;
        env.ctx = this;
        core = std::make_unique<kiln::gate::GameFunctionsCore>(env);
        s_active = this;
        wrapped = *core->table();
        wrapped.subscribe = &wrap_subscribe;
        wrapped.unsubscribe = &wrap_unsubscribe;
        kiln::gate::functions::bind(&wrapped);
    }
};

}  // namespace kiln_npcai_test
