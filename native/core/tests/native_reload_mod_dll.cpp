// SPDX-License-Identifier: MIT
// Test native mod DLL for native_reload_win.exe (test-native-reload-wine.sh).
// Built once and shadow-copied for every generation into .hot/<stem>.<pid>.<gen>.dll so real LoadLibraryExW,
// SRWLOCK leases, kiln.hooks raw detours, keep(), prepare/ready/resume and SEH faults run under Wine.
#include <windows.h>

#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstring>

#include "kiln_native.h"
#include "services/kiln_hooks.h"

namespace {

// Shared control block exchanged between host and DLL generations via ctx->keep("wine.reload.ctrl", ...).
struct SharedCtrl {
    uintptr_t target_fn1 = 0;
    uintptr_t target_fn2 = 0;
    int32_t decline_prepare = 0;
    int32_t fail_init_rc = 0;
    int32_t fault_init_seh = 0;
    int32_t install_fn2 = 0;
    int32_t register_before_fail = 0;
    int32_t keep_mismatch_ok = 0;
    std::atomic<uint64_t> fn1_calls{0};
    std::atomic<uint64_t> fn2_calls{0};
    std::atomic<uint32_t> ready_count{0};
    std::atomic<uint32_t> resume_count{0};
    std::atomic<uint32_t> prepare_count{0};
    char decline_msg[128];
    char last_resume_reason[256];
};

const KilnNativeContext* g_ctx = nullptr;
SharedCtrl* g_ctrl = nullptr;
using TargetFn = int(__fastcall*)(int);
void* g_orig1 = nullptr;
void* g_orig2 = nullptr;

int __fastcall hk_fn1(int x) {
    const int base = reinterpret_cast<TargetFn>(g_orig1)(x);
    kiln::NativeLease lease(g_ctx);
    if (!lease || !g_ctrl) return base;
    g_ctrl->fn1_calls.fetch_add(1, std::memory_order_relaxed);
    return base + static_cast<int>(g_ctx->generation);
}

int __fastcall hk_fn2(int x) {
    const int base = reinterpret_cast<TargetFn>(g_orig2)(x);
    kiln::NativeLease lease(g_ctx);
    if (!lease || !g_ctrl) return base;
    g_ctrl->fn2_calls.fetch_add(1, std::memory_order_relaxed);
    return base + 500;
}

__declspec(noinline) void trigger_access_violation() {
    volatile int* bad = nullptr;
    *bad = 42;
}

}  // namespace

extern "C" __declspec(dllexport) int KILN_CALL kiln_native_init(const KilnNativeContext* ctx) {
    if (!ctx || !KILN_NATIVE_CONTEXT_HAS(ctx, keep) || !ctx->keep) return KILN_NATIVE_INIT_UNSUPPORTED;
    g_ctx = ctx;

    void* p = nullptr;
    size_t sz = 0;
    if (ctx->keep("wine.reload.ctrl", sizeof(SharedCtrl), &p, &sz) != KILN_OK || !p || sz != sizeof(SharedCtrl))
        return KILN_NATIVE_INIT_FAILED;
    g_ctrl = static_cast<SharedCtrl*>(p);

    // Verify keep() size mismatch returns KILN_NATIVE_ERR_SIZE_MISMATCH + winning size, never crashes.
    void* mp = reinterpret_cast<void*>(1);
    size_t msz = 0;
    if (ctx->keep("wine.reload.ctrl", sizeof(SharedCtrl) + 32, &mp, &msz) == KILN_NATIVE_ERR_SIZE_MISMATCH &&
        mp == nullptr && msz == sizeof(SharedCtrl)) {
        g_ctrl->keep_mismatch_ok = 1;
    }

    const auto* hooks = static_cast<const KilnHooksApi*>(
        ctx->api->service(KilnStr{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1}, 2));
    if (!hooks || !hooks->raw_detour) return KILN_NATIVE_INIT_FAILED;

    KilnHookOrder ord{};
    ord.size = sizeof ord;
    ord.priority = 10;
    ord.label = KilnStr{"mod-a/fn1", 9};

    if (g_ctrl->register_before_fail && (g_ctrl->fail_init_rc != 0 || g_ctrl->fault_init_seh != 0)) {
        KilnHandle h = 0;
        (void)hooks->raw_detour(ctx->owner, g_ctrl->target_fn1, &ord, reinterpret_cast<void*>(&hk_fn1), &g_orig1, &h);
    }

    if (g_ctrl->fault_init_seh) {
        trigger_access_violation();
    }
    if (g_ctrl->fail_init_rc != 0) {
        return g_ctrl->fail_init_rc;
    }

    KilnHandle h1 = 0;
    if (hooks->raw_detour(ctx->owner, g_ctrl->target_fn1, &ord, reinterpret_cast<void*>(&hk_fn1), &g_orig1, &h1) !=
        KILN_OK)
        return KILN_NATIVE_INIT_FAILED;

    if (g_ctrl->install_fn2) {
        KilnHookOrder ord2{};
        ord2.size = sizeof ord2;
        ord2.priority = 10;
        ord2.label = KilnStr{"mod-a/fn2", 9};
        KilnHandle h2 = 0;
        if (hooks->raw_detour(ctx->owner, g_ctrl->target_fn2, &ord2, reinterpret_cast<void*>(&hk_fn2), &g_orig2, &h2) !=
            KILN_OK)
            return KILN_NATIVE_INIT_FAILED;
    }
    return KILN_NATIVE_INIT_OK;
}

extern "C" __declspec(dllexport) int KILN_CALL kiln_mod_prepare(char* reason, size_t cap) {
    if (!g_ctrl) return 0;
    g_ctrl->prepare_count.fetch_add(1, std::memory_order_relaxed);
    if (g_ctrl->decline_prepare) {
        if (reason && cap > 0) {
            std::snprintf(reason, cap, "%s", g_ctrl->decline_msg);
        }
        return 1;
    }
    return 0;
}

extern "C" __declspec(dllexport) void KILN_CALL kiln_mod_ready(const KilnNativeContext*) {
    if (g_ctrl) g_ctrl->ready_count.fetch_add(1, std::memory_order_relaxed);
}

extern "C" __declspec(dllexport) void KILN_CALL kiln_mod_resume(const char* reason) {
    if (!g_ctrl) return;
    g_ctrl->resume_count.fetch_add(1, std::memory_order_relaxed);
    std::snprintf(g_ctrl->last_resume_reason, sizeof(g_ctrl->last_resume_reason), "%s", reason ? reason : "");
}
