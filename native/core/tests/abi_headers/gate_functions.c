/* SPDX-License-Identifier: MIT
 * kiln.gate.functions v1 (abi/services/kiln_gate_functions.h): every size, alignment, offset, constant and error code,
 * compiled as C11 and C++20/23 by test-abi-headers.sh (also for Windows x64 when cc is clang). */
#include <stddef.h>

#include "services/kiln_gate_functions.h"

#ifdef __cplusplus
#define KILN_GF_TEST_ASSERT static_assert
#define KILN_GF_TEST_ALIGNOF alignof
#else
#define KILN_GF_TEST_ASSERT _Static_assert
#define KILN_GF_TEST_ALIGNOF _Alignof
#endif

/* Constants */
KILN_GF_TEST_ASSERT(KILN_GATE_FUNCTIONS_VERSION == 1u, "version");
KILN_GF_TEST_ASSERT(KILN_GF_SIDE_SERVER == 1u && KILN_GF_SIDE_CLIENT == 2u && KILN_GF_SIDE_BOTH == 3u, "side");
KILN_GF_TEST_ASSERT(KILN_GF_THREAD_ANY == 0u && KILN_GF_THREAD_SERVER_TICK == 1u &&
                    KILN_GF_THREAD_CLIENT_MAIN == 2u && KILN_GF_THREAD_RENDER == 3u &&
                    KILN_GF_THREAD_JOB_WORKER == 4u, "thread");
KILN_GF_TEST_ASSERT(KILN_GF_STABILITY_INTERNAL == 1u && KILN_GF_STABILITY_SERVICE == 2u &&
                    KILN_GF_STABILITY_ADVANCED == 3u, "stability");
KILN_GF_TEST_ASSERT(KILN_GF_MODE_CALL == 1u && KILN_GF_MODE_OBSERVE == 2u && KILN_GF_MODE_BEFORE == 4u &&
                    KILN_GF_MODE_AFTER == 8u && KILN_GF_MODE_CANCEL == 16u && KILN_GF_MODE_OVERRIDE == 32u, "modes");
KILN_GF_TEST_ASSERT(KILN_GF_PHASE_OBSERVE == 1u && KILN_GF_PHASE_BEFORE == 2u &&
                    KILN_GF_PHASE_AFTER == 3u && KILN_GF_PHASE_OVERRIDE == 4u, "phase");
KILN_GF_TEST_ASSERT(KILN_GF_TAP_OBSERVE == 1u && KILN_GF_TAP_MODIFY == 2u, "tap mode");
KILN_GF_TEST_ASSERT(KILN_GF_STATE_UNRESOLVED == 0u && KILN_GF_STATE_RESOLVED == 1u &&
                    KILN_GF_STATE_HOOKED == 2u && KILN_GF_STATE_FAULTED == 3u &&
                    KILN_GF_STATE_UNAVAILABLE == 4u, "state");
KILN_GF_TEST_ASSERT(KILN_GF_ERR_FAULTED == 200 && KILN_GF_ERR_MODE_DENIED == 201 &&
                    KILN_GF_ERR_WRONG_SIDE == 202 && KILN_GF_ERR_STABILITY_DENIED == 203 &&
                    KILN_GF_ERR_USE_SLOW_CALL == 204, "errors");
KILN_GF_TEST_ASSERT(KILN_GF_CALL_CANCELLED == 1u && KILN_GF_CALL_OVERRIDDEN == 2u &&
                    KILN_GF_CALL_ORIG_CALLED == 4u && KILN_GF_CALL_UNWINDING == 8u, "call flags");
KILN_GF_TEST_ASSERT(KILN_GF_CALL_EX_BYPASS_ALL == 1u && KILN_GF_CALL_EX_DOWNSTREAM == 2u, "call_ex flags");
KILN_GF_TEST_ASSERT(KILN_GF_SUB_CHECKED == 1u && KILN_GF_SUB_ADVANCED_MOD == 2u &&
                    KILN_GF_SUB_TYPED_ISOLATED == 4u && KILN_GF_SUB_NO_CALLER == 8u, "sub flags");

/* Register bitmasks */
KILN_GF_TEST_ASSERT(KILN_GF_REG_XMM0 == ((uint64_t)1u << 0) && KILN_GF_REG_XMM15 == ((uint64_t)1u << 15), "xmm masks");
KILN_GF_TEST_ASSERT(KILN_GF_REG_RAX == ((uint64_t)1u << 16) && KILN_GF_REG_RBX == ((uint64_t)1u << 17) &&
                    KILN_GF_REG_RCX == ((uint64_t)1u << 18) && KILN_GF_REG_RDX == ((uint64_t)1u << 19) &&
                    KILN_GF_REG_RSI == ((uint64_t)1u << 20) && KILN_GF_REG_RDI == ((uint64_t)1u << 21) &&
                    KILN_GF_REG_RBP == ((uint64_t)1u << 22) && KILN_GF_REG_RSP == ((uint64_t)1u << 23) &&
                    KILN_GF_REG_R8 == ((uint64_t)1u << 24) && KILN_GF_REG_R9 == ((uint64_t)1u << 25) &&
                    KILN_GF_REG_R10 == ((uint64_t)1u << 26) && KILN_GF_REG_R11 == ((uint64_t)1u << 27) &&
                    KILN_GF_REG_R12 == ((uint64_t)1u << 28) && KILN_GF_REG_R13 == ((uint64_t)1u << 29) &&
                    KILN_GF_REG_R14 == ((uint64_t)1u << 30) && KILN_GF_REG_R15 == ((uint64_t)1u << 31), "gpr masks");
KILN_GF_TEST_ASSERT(KILN_GF_REG_RFLAGS == ((uint64_t)1u << 32) &&
                    KILN_GF_REG_TRAMPOLINE_RSP == ((uint64_t)1u << 33) &&
                    KILN_GF_REG_RIP == ((uint64_t)1u << 34), "special reg masks");

/* KilnGameFuncCall */
KILN_GF_TEST_ASSERT(sizeof(KilnGameFuncCall) == 48 && KILN_GF_TEST_ALIGNOF(KilnGameFuncCall) == 8, "KilnGameFuncCall");
KILN_GF_TEST_ASSERT(offsetof(KilnGameFuncCall, size) == 0 && offsetof(KilnGameFuncCall, flags) == 4 &&
                    offsetof(KilnGameFuncCall, func_id) == 8 && offsetof(KilnGameFuncCall, pad) == 12 &&
                    offsetof(KilnGameFuncCall, frame) == 16 && offsetof(KilnGameFuncCall, caller) == 24 &&
                    offsetof(KilnGameFuncCall, handle) == 32 && offsetof(KilnGameFuncCall, reserved) == 40,
                    "KilnGameFuncCall offsets");

/* KilnGameFuncInfo */
KILN_GF_TEST_ASSERT(sizeof(KilnGameFuncInfo) == 416 && KILN_GF_TEST_ALIGNOF(KilnGameFuncInfo) == 8, "KilnGameFuncInfo");
KILN_GF_TEST_ASSERT(offsetof(KilnGameFuncInfo, size) == 0 && offsetof(KilnGameFuncInfo, stable_id) == 4 &&
                    offsetof(KilnGameFuncInfo, side) == 8 && offsetof(KilnGameFuncInfo, thread) == 12 &&
                    offsetof(KilnGameFuncInfo, stability) == 16 && offsetof(KilnGameFuncInfo, modes) == 20 &&
                    offsetof(KilnGameFuncInfo, tap_count) == 24 && offsetof(KilnGameFuncInfo, state) == 28 &&
                    offsetof(KilnGameFuncInfo, subscriber_count) == 32 && offsetof(KilnGameFuncInfo, override_count) == 36 &&
                    offsetof(KilnGameFuncInfo, conflict_count) == 40 && offsetof(KilnGameFuncInfo, flags) == 44 &&
                    offsetof(KilnGameFuncInfo, address) == 48 && offsetof(KilnGameFuncInfo, rva) == 56 &&
                    offsetof(KilnGameFuncInfo, id) == 64 && offsetof(KilnGameFuncInfo, symbol) == 160 &&
                    offsetof(KilnGameFuncInfo, capability) == 256 && offsetof(KilnGameFuncInfo, display_name) == 320,
                    "KilnGameFuncInfo offsets");

/* KilnGameFuncTapInfo */
KILN_GF_TEST_ASSERT(sizeof(KilnGameFuncTapInfo) == 288 && KILN_GF_TEST_ALIGNOF(KilnGameFuncTapInfo) == 8,
                    "KilnGameFuncTapInfo");
KILN_GF_TEST_ASSERT(offsetof(KilnGameFuncTapInfo, size) == 0 && offsetof(KilnGameFuncTapInfo, func_id) == 4 &&
                    offsetof(KilnGameFuncTapInfo, tap_index) == 8 && offsetof(KilnGameFuncTapInfo, mode) == 12 &&
                    offsetof(KilnGameFuncTapInfo, checked) == 16 && offsetof(KilnGameFuncTapInfo, state) == 20 &&
                    offsetof(KilnGameFuncTapInfo, subscriber_count) == 24 && offsetof(KilnGameFuncTapInfo, pad) == 28 &&
                    offsetof(KilnGameFuncTapInfo, read_mask) == 32 && offsetof(KilnGameFuncTapInfo, write_mask) == 40 &&
                    offsetof(KilnGameFuncTapInfo, address) == 48 && offsetof(KilnGameFuncTapInfo, rva) == 56 &&
                    offsetof(KilnGameFuncTapInfo, name) == 64 && offsetof(KilnGameFuncTapInfo, symbol) == 128 &&
                    offsetof(KilnGameFuncTapInfo, capability) == 224, "KilnGameFuncTapInfo offsets");

/* KilnGameFuncSubDesc */
KILN_GF_TEST_ASSERT(sizeof(KilnGameFuncSubDesc) == 56 && KILN_GF_TEST_ALIGNOF(KilnGameFuncSubDesc) == 8,
                    "KilnGameFuncSubDesc");
KILN_GF_TEST_ASSERT(offsetof(KilnGameFuncSubDesc, size) == 0 && offsetof(KilnGameFuncSubDesc, func_id) == 4 &&
                    offsetof(KilnGameFuncSubDesc, phase) == 8 && offsetof(KilnGameFuncSubDesc, priority) == 12 &&
                    offsetof(KilnGameFuncSubDesc, flags) == 16 && offsetof(KilnGameFuncSubDesc, pad) == 20 &&
                    offsetof(KilnGameFuncSubDesc, label) == 24 && offsetof(KilnGameFuncSubDesc, destroy_user) == 40 &&
                    offsetof(KilnGameFuncSubDesc, on_disabled) == 48,
                    "KilnGameFuncSubDesc offsets");

/* KilnGameFuncTapDesc */
KILN_GF_TEST_ASSERT(sizeof(KilnGameFuncTapDesc) == 56 && KILN_GF_TEST_ALIGNOF(KilnGameFuncTapDesc) == 8,
                    "KilnGameFuncTapDesc");
KILN_GF_TEST_ASSERT(offsetof(KilnGameFuncTapDesc, size) == 0 && offsetof(KilnGameFuncTapDesc, func_id) == 4 &&
                    offsetof(KilnGameFuncTapDesc, tap_index) == 8 && offsetof(KilnGameFuncTapDesc, mode) == 12 &&
                    offsetof(KilnGameFuncTapDesc, priority) == 16 && offsetof(KilnGameFuncTapDesc, flags) == 20 &&
                    offsetof(KilnGameFuncTapDesc, label) == 24 && offsetof(KilnGameFuncTapDesc, destroy_user) == 40 &&
                    offsetof(KilnGameFuncTapDesc, on_disabled) == 48,
                    "KilnGameFuncTapDesc offsets");

/* KilnGameCallPointInfo */
KILN_GF_TEST_ASSERT(sizeof(KilnGameCallPointInfo) == 688 && KILN_GF_TEST_ALIGNOF(KilnGameCallPointInfo) == 4,
                    "KilnGameCallPointInfo");
KILN_GF_TEST_ASSERT(offsetof(KilnGameCallPointInfo, size) == 0 && offsetof(KilnGameCallPointInfo, func_id) == 4 &&
                    offsetof(KilnGameCallPointInfo, call_index) == 8 && offsetof(KilnGameCallPointInfo, callee_id) == 12 &&
                    offsetof(KilnGameCallPointInfo, available) == 16 && offsetof(KilnGameCallPointInfo, wrappers) == 20 &&
                    offsetof(KilnGameCallPointInfo, name) == 24 && offsetof(KilnGameCallPointInfo, display_name) == 152 &&
                    offsetof(KilnGameCallPointInfo, callee) == 248 && offsetof(KilnGameCallPointInfo, reason) == 344 &&
                    offsetof(KilnGameCallPointInfo, symbol) == 592,
                    "KilnGameCallPointInfo offsets");

/* KilnGameCallPointLink */
KILN_GF_TEST_ASSERT(sizeof(KilnGameCallPointLink) == 184 && KILN_GF_TEST_ALIGNOF(KilnGameCallPointLink) == 8,
                    "KilnGameCallPointLink");
KILN_GF_TEST_ASSERT(offsetof(KilnGameCallPointLink, size) == 0 && offsetof(KilnGameCallPointLink, priority) == 4 &&
                    offsetof(KilnGameCallPointLink, newest_first) == 8 && offsetof(KilnGameCallPointLink, pad) == 12 &&
                    offsetof(KilnGameCallPointLink, handle) == 16 && offsetof(KilnGameCallPointLink, owner) == 24 &&
                    offsetof(KilnGameCallPointLink, label) == 88,
                    "KilnGameCallPointLink offsets");

/* KilnGateFunctionsApi */
KILN_GF_TEST_ASSERT(sizeof(KilnGateFunctionsApi) == 248 && KILN_GF_TEST_ALIGNOF(KilnGateFunctionsApi) == 8,
                    "KilnGateFunctionsApi");
KILN_GF_TEST_ASSERT(offsetof(KilnGateFunctionsApi, header) == 0 &&
                    offsetof(KilnGateFunctionsApi, find) == 8 &&
                    offsetof(KilnGateFunctionsApi, find_by_symbol) == 16 &&
                    offsetof(KilnGateFunctionsApi, info) == 24 &&
                    offsetof(KilnGateFunctionsApi, count) == 32 &&
                    offsetof(KilnGateFunctionsApi, at) == 40 &&
                    offsetof(KilnGateFunctionsApi, tap_info) == 48 &&
                    offsetof(KilnGateFunctionsApi, subscribe) == 56 &&
                    offsetof(KilnGateFunctionsApi, subscribe_tap) == 64 &&
                    offsetof(KilnGateFunctionsApi, unsubscribe) == 72 &&
                    offsetof(KilnGateFunctionsApi, revoke_owner) == 80 &&
                    offsetof(KilnGateFunctionsApi, call) == 88 &&
                    offsetof(KilnGateFunctionsApi, call_original) == 96 &&
                    offsetof(KilnGateFunctionsApi, set_fake) == 104 &&
                    offsetof(KilnGateFunctionsApi, clear_fake) == 112 &&
                    offsetof(KilnGateFunctionsApi, invoke_hook_for_test) == 120 &&
                    offsetof(KilnGateFunctionsApi, trigger_tap_for_test) == 128 &&
                    offsetof(KilnGateFunctionsApi, resolve_address) == 136 &&
                    offsetof(KilnGateFunctionsApi, report_json) == 144 &&
                    offsetof(KilnGateFunctionsApi, call_ex) == 152 &&
                    offsetof(KilnGateFunctionsApi, state) == 160 &&
                    offsetof(KilnGateFunctionsApi, tap_state) == 168 &&
                    offsetof(KilnGateFunctionsApi, address) == 176 &&
                    offsetof(KilnGateFunctionsApi, tap_address) == 184 &&
                    offsetof(KilnGateFunctionsApi, prepare_call) == 192 &&
                    offsetof(KilnGateFunctionsApi, note_call_fault) == 200 &&
                    offsetof(KilnGateFunctionsApi, wrap) == 208 &&
                    offsetof(KilnGateFunctionsApi, wrap_call) == 216 &&
                    offsetof(KilnGateFunctionsApi, find_call) == 224 &&
                    offsetof(KilnGateFunctionsApi, call_at) == 232 &&
                    offsetof(KilnGateFunctionsApi, call_link) == 240,
                    "KilnGateFunctionsApi offsets");
