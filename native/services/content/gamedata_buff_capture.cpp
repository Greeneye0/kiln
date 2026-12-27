// SPDX-License-Identifier: MIT
// gate: binder definitions (swaps volatile R8 to Kiln's filtered BuffTypeCollectionResource for characters/Capture inside saves/CapturesDone)
// gate: raw-function mid-hook at saves/CapturesDone -> characters/Capture (gamedata/BuffCaptureCall) swaps volatile R8 before the call while keeping R12 and [rbp+res_off] untouched for the post-loop unlock
#include <windows.h>

#include <cstring>
#include <string>

#include "game_functions/characters.g.h"
#include "gamedata.h"
#include "gamedata_buff_capture.h"
#include "kiln_hook.hpp"
#include "services/kiln_caps.h"

namespace kc::gd::buff_capture {
namespace {

constexpr const char* kFeature = "gamedata.buff_clone_save_layout";
constexpr const char* kCapRow = "gamedata.buff_clone_save";

// Expected 18-byte non-RIP-relative setup at gamedata/BuffCaptureCall before `E8 <rel32 characters/Capture>`:
//   mov [rsp+0x28], rax; lea rcx, [rbp-0x39]; lea rax, [r14+0x54]; mov [rsp+0x20], rax
// kiln-game-value: sigdb gamedata/BuffCaptureCall
constexpr uint8_t kExpectedWindow[kCaptureCallCleanRoom] = {
    0x48, 0x89, 0x44, 0x24, 0x28,
    0x48, 0x8D, 0x4D, 0xC7,
    0x49, 0x8D, 0x46, 0x54,
    0x48, 0x89, 0x44, 0x24, 0x20,
};

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

bool resolve_sym(const KilnApi* api, const char* name, uintptr_t* out) {
    return api && api->symbol && api->symbol(ks(name), out) == KILN_OK && *out != 0;
}

bool resolve_const(const KilnApi* api, const char* name, int64_t* out) {
    return api && api->constant && api->constant(ks(name), out) == KILN_OK;
}

void report_cap(const KilnApi* api, KilnOwner owner, uint32_t state, uint32_t reason, const std::string& detail) {
    if (!api || !api->service) return;
    const auto* caps = static_cast<const KilnCapsApi*>(api->service(ks(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    if (!caps || !caps->report) return;
    caps->report(owner, ks(kCapRow), state, reason, KilnStr{detail.data(), detail.size()});
}

namespace capture = kiln::gate::functions::characters::capture;
kiln::gate::functions::Subscription g_after;
thread_local CaptureSwapState::Pin t_capture;

void KILN_CALL on_capture_call_mid(KilnRegisters* regs, void*) { global_swap().on_mid(regs, t_capture); }

void on_capture_end(capture::AfterEvent& ev) { t_capture.after(reinterpret_cast<uintptr_t>(ev.opaque3)); }

bool verify_site(const KilnHooksApi* hooks, const CaptureLayout& lay, std::string* why) {
    if (!hooks || hooks->header.size < offsetof(KilnHooksApi, mid2_checked) + sizeof(hooks->mid2_checked) ||
        !hooks->read_original || !hooks->code_state || !hooks->mid2_checked) {
        *why = "kiln.hooks v2 (read_original, code_state, mid2_checked) is unavailable";
        return false;
    }
    uint32_t st = KILN_CODE_UNKNOWN;
    uint64_t gen = 0;
    if (hooks->code_state(lay.call_site, kCaptureCallCleanRoom + 5u, &st, &gen) != KILN_OK || st != KILN_CODE_ORIGINAL) {
        *why = "gamedata/BuffCaptureCall is not original code (another patch modified the site)";
        return false;
    }
    uint8_t bytes[kCaptureCallCleanRoom + 5u]{};
    if (hooks->read_original(lay.call_site, bytes, sizeof bytes) != KILN_OK) {
        *why = "failed to read original bytes at gamedata/BuffCaptureCall";
        return false;
    }
    if (std::memcmp(bytes, kExpectedWindow, kCaptureCallCleanRoom) != 0) {
        *why = "unexpected instruction bytes at gamedata/BuffCaptureCall";
        return false;
    }
    if (bytes[kCaptureCallCleanRoom] != 0xE8u) {
        *why = "expected E8 CALL to characters/Capture after gamedata/BuffCaptureCall window";
        return false;
    }
    int32_t rel = 0;
    std::memcpy(&rel, bytes + kCaptureCallCleanRoom + 1u, sizeof rel);
    const uintptr_t target = lay.call_site + kCaptureCallCleanRoom + 5u + static_cast<intptr_t>(rel);
    if (target != lay.capture_fn) {
        *why = "gamedata/BuffCaptureCall CALL target disagrees with gamedata/BuffCaptureFn";
        return false;
    }
    return true;
}

bool g_armed = false;
KilnHandle g_hook = 0;

}  // namespace

void arm(const KilnApi* api, KilnOwner owner) {
    if (g_armed || !api) return;
    g_armed = true;

    const auto* caps = static_cast<const KilnCapsApi*>(
        api->service ? api->service(ks(KILN_CAPS_SERVICE), KILN_CAPS_VERSION) : nullptr);
    if (caps && kiln_caps_held(caps, ks(kCapRow))) {
        report_cap(api, owner, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "held by capability policy");
        return;
    }

    KilnBuildInfo build{};
    build.size = sizeof build;
    if (!api->build_info || api->build_info(&build) != KILN_OK || !build.verified || !build.hooks_enabled) {
        report_cap(api, owner, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY,
                   "buff clone save requires a verified build with hooks enabled");
        return;
    }

    if (!api->feature || !api->feature(ks(kFeature))) {
        report_cap(api, owner, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
                   "sigdb feature gamedata.buff_clone_save_layout did not resolve on this build");
        return;
    }

    CaptureLayout lay{};
    const bool ok_sig =
        resolve_const(api, "gamedata/buff_capture_call.res_off", &lay.res_off) &&
        resolve_const(api, "gamedata/buff_capture_call.mgr_off", &lay.mgr_off) &&
        resolve_const(api, "gamedata/buff_capture_call.home_r8", &lay.home_r8) &&
        resolve_sym(api, "gamedata/BuffCaptureCall", &lay.call_site) &&
        resolve_sym(api, "gamedata/BuffCaptureFn", &lay.capture_fn);
    if (!ok_sig || !lay.valid()) {
        report_cap(api, owner, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
                   "sigdb layout invariants for gamedata/BuffCaptureCall did not hold on this build");
        return;
    }

    uintptr_t cap_sym = 0;
    if (resolve_sym(api, "characters/Capture", &cap_sym) && cap_sym != lay.capture_fn) {
        report_cap(api, owner, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
                   "gamedata/BuffCaptureFn disagrees with characters/Capture");
        return;
    }

    const KilnHooksApi* hooks = kiln::hooks_v2(api);
    std::string why;
    if (!verify_site(hooks, lay, &why)) {
        LOGW("gamedata: buff clone save off: %s", why.c_str());
        report_cap(api, owner, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, why);
        return;
    }

    // A pin cannot be reused until the game has finished with R8. A missed AFTER leaves the pin busy.
    if (!capture::is_resolved() || capture::address() != lay.capture_fn) {
        report_cap(api, owner, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, "characters/Capture not verified");
        return;
    }
    g_after = capture::after(owner, &on_capture_end, INT32_MAX, 0, "content/BuffCaptureEnd");
    if (!g_after.ok()) {
        report_cap(api, owner, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "characters/Capture after subscription failed");
        return;
    }

    KilnHookOrder order{};
    order.size = sizeof order;
    order.label = ks("content/BuffCaptureCall");
    uint32_t unchecked = 0;
    if (const KilnResult rc = hooks->mid2_checked(owner, lay.call_site, &order, &on_capture_call_mid, nullptr, &g_hook, &unchecked);
        rc != KILN_OK || !g_hook) {
        g_after.reset();
        why = "mid2_checked at gamedata/BuffCaptureCall failed (rc " + std::to_string(rc) +
              ", unchecked " + std::to_string(unchecked) + ")";
        LOGW("gamedata: buff clone save off: %s", why.c_str());
        report_cap(api, owner, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
        return;
    }

    hook_armed_flag().store(true, std::memory_order_release);
    report_cap(api, owner, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE,
               "explicitly-saved buff clones exposed to character capture via filtered capture table");
    LOGI("gamedata: buff clone save armed at BuffCaptureCall (%p -> Capture %p)",
         reinterpret_cast<void*>(lay.call_site), reinterpret_cast<void*>(lay.capture_fn));
}

}  // namespace kc::gd::buff_capture
