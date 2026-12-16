// SPDX-License-Identifier: MIT
// gate: binder raw (kiln.internal.game_functions.host: managed-host dynamic game-function publication table)
// Core-internal managed-host publication and dispatch bridge over GameFunctionsCore.
// Exposed solely through api_service_managed_host when hooks are enabled; never resolvable by plugins,
// native mods, or signed services, and reserved from external registration.
#pragma once

#include <cstddef>
#include <cstdint>
#include <string_view>

#include "game_functions_core.h"

#define KILN_GAME_FUNCTIONS_HOST_SERVICE "kiln.internal.game_functions.host"
#define KILN_GAME_FUNCTIONS_HOST_VERSION 1u

// KilnDynamicGameFuncDesc.flags
#define KILN_GF_DYN_NATIVE_CALLABLE (1u << 0)

// KilnGameFunctionsHostApi.read_entry_text field selectors
#define KILN_GF_TEXT_ID 1u
#define KILN_GF_TEXT_DISPLAY_NAME 2u
#define KILN_GF_TEXT_OWNER 3u
#define KILN_GF_TEXT_VERSION 4u

namespace kiln::gate::dynamic_host {

using DynamicCallFn = KilnResult(KILN_CALL*)(void* host_ctx, KilnOwner caller, uint32_t stable_id,
                                             uint64_t generation, KilnCallFrame* frame);
using DynamicOnSubscribeFn = KilnResult(KILN_CALL*)(void* host_ctx, uint64_t generation, KilnHandle sub_handle,
                                                    KilnOwner sub_owner, uint32_t phase, int32_t priority,
                                                    uint32_t boundary, uint64_t seq, KilnStr owner_name,
                                                    KilnStr label);
using DynamicOnUnsubscribeFn = void(KILN_CALL*)(void* host_ctx, uint64_t generation, KilnHandle sub_handle);
using DynamicReleaseFn = void(KILN_CALL*)(void* host_ctx);
using DynamicOrigFn = KilnResult(KILN_CALL*)(void* orig_ctx, KilnCallFrame* frame);

struct KilnDynamicGameFuncDesc {
    uint32_t size;
    uint32_t side;
    uint32_t thread;
    uint32_t modes;
    uint32_t state;
    uint32_t flags;
    uint32_t arg_count;
    uint32_t stack_args;
    KilnOwner provider_owner;
    KilnStr id;
    KilnStr owner_id;
    KilnStr display_name;
    KilnStr version;
    void* host_ctx;
    DynamicCallFn call_fn;
    DynamicOnSubscribeFn on_sub;
    DynamicOnUnsubscribeFn on_unsub;
    DynamicReleaseFn release_fn;
};

struct KilnDynamicPublishOut {
    uint32_t size;
    uint32_t stable_id;
    uint64_t generation;
};

struct KilnDynamicSubSummary {
    uint32_t phase;
    int32_t priority;
    KilnStr owner;
    KilnStr label;
};

struct KilnDynamicSyncDesc {
    uint32_t size;
    uint32_t state;
    uint32_t subscriber_count;
    uint32_t override_count;
    uint32_t sub_summary_count;
    uint32_t override_summary_count;
    const KilnDynamicSubSummary* sub_summaries;
    const KilnDynamicSubSummary* override_summaries;
};

struct KilnDynamicInvokeOut {
    uint32_t size;
    uint32_t orig_called;
    int32_t orig_rc;
    uint32_t faulted;
};

struct KilnGameFunctionsHostApi {
    KilnServiceHeader header;
    void* context;
    KilnResult(KILN_CALL* publish_dynamic)(void* ctx, const KilnDynamicGameFuncDesc* desc,
                                           KilnDynamicPublishOut* out);
    KilnResult(KILN_CALL* sync_dynamic)(void* ctx, uint32_t stable_id, uint64_t generation,
                                        const KilnDynamicSyncDesc* sync);
    void(KILN_CALL* record_dynamic_call)(void* ctx, uint32_t stable_id, uint64_t generation, uint32_t faulted);
    KilnResult(KILN_CALL* freeze_dynamic)(void* ctx, uint32_t stable_id, uint64_t generation, uint32_t state);
    KilnResult(KILN_CALL* retire_dynamic)(void* ctx, uint32_t stable_id, uint64_t generation);
    KilnResult(KILN_CALL* invoke_dynamic_sub)(void* ctx, uint32_t stable_id, uint64_t generation,
                                              KilnHandle sub_handle, KilnGameFuncCall* call,
                                              DynamicOrigFn orig_fn, void* orig_ctx,
                                              KilnDynamicInvokeOut* out);
    KilnResult(KILN_CALL* disable_dynamic_sub)(void* ctx, uint32_t stable_id, uint64_t generation,
                                               KilnHandle sub_handle, uint32_t phase);
    KilnResult(KILN_CALL* read_entry_text)(void* ctx, uint32_t stable_id, uint32_t field,
                                           char* buf, size_t cap, size_t* out_len);
    uint32_t(KILN_CALL* derive_stable_id)(void* ctx, KilnStr id);
};

// kiln-game-value: not a game value: Kiln's private managed-host ABI shared with NativeLibraryGameRegistry.
static_assert(sizeof(KilnDynamicGameFuncDesc) == 144 &&
              offsetof(KilnDynamicGameFuncDesc, provider_owner) == 32 &&
              offsetof(KilnDynamicGameFuncDesc, id) == 40 &&
              offsetof(KilnDynamicGameFuncDesc, owner_id) == 56 &&
              offsetof(KilnDynamicGameFuncDesc, display_name) == 72 &&
              offsetof(KilnDynamicGameFuncDesc, version) == 88 &&
              offsetof(KilnDynamicGameFuncDesc, host_ctx) == 104 &&
              offsetof(KilnDynamicGameFuncDesc, call_fn) == 112 &&
              offsetof(KilnDynamicGameFuncDesc, on_sub) == 120 &&
              offsetof(KilnDynamicGameFuncDesc, on_unsub) == 128 &&
              offsetof(KilnDynamicGameFuncDesc, release_fn) == 136);
static_assert(sizeof(KilnDynamicPublishOut) == 16 &&
              offsetof(KilnDynamicPublishOut, stable_id) == 4 &&
              offsetof(KilnDynamicPublishOut, generation) == 8);
static_assert(sizeof(KilnDynamicSubSummary) == 40 &&
              offsetof(KilnDynamicSubSummary, priority) == 4 &&
              offsetof(KilnDynamicSubSummary, owner) == 8 &&
              offsetof(KilnDynamicSubSummary, label) == 24);
static_assert(sizeof(KilnDynamicSyncDesc) == 40 &&
              offsetof(KilnDynamicSyncDesc, sub_summaries) == 24 &&
              offsetof(KilnDynamicSyncDesc, override_summaries) == 32);
static_assert(sizeof(KilnDynamicInvokeOut) == 16 &&
              offsetof(KilnDynamicInvokeOut, orig_called) == 4 &&
              offsetof(KilnDynamicInvokeOut, orig_rc) == 8 &&
              offsetof(KilnDynamicInvokeOut, faulted) == 12);
static_assert(sizeof(KilnGameFunctionsHostApi) == 88 &&
              offsetof(KilnGameFunctionsHostApi, context) == 8 &&
              offsetof(KilnGameFunctionsHostApi, publish_dynamic) == 16 &&
              offsetof(KilnGameFunctionsHostApi, derive_stable_id) == 80);

class Bridge {
    GameFunctionsCore& core_;
    bool (*managed_)(KilnOwner);

    static KilnResult KILN_CALL publish_dynamic(void* ctx, const KilnDynamicGameFuncDesc* desc,
                                                KilnDynamicPublishOut* out) noexcept {
        if (!ctx || !desc || !out) return KILN_ERR_INVALID_ARGUMENT;
        auto& self = *static_cast<Bridge*>(ctx);
        if (!self.managed_ || desc->provider_owner == 0) return KILN_ERR_INVALID_ARGUMENT;
        try {
            if (!self.managed_(desc->provider_owner)) return KILN_ERR_INVALID_ARGUMENT;
            return self.core_.publish_dynamic(desc, out);
        } catch (...) {
            return KILN_ERR_INTERNAL;
        }
    }

    static KilnResult KILN_CALL sync_dynamic(void* ctx, uint32_t stable_id, uint64_t generation,
                                             const KilnDynamicSyncDesc* sync) noexcept {
        if (!ctx || !sync) return KILN_ERR_INVALID_ARGUMENT;
        try {
            return static_cast<Bridge*>(ctx)->core_.sync_dynamic(stable_id, generation, sync);
        } catch (...) {
            return KILN_ERR_INTERNAL;
        }
    }

    static void KILN_CALL record_dynamic_call(void* ctx, uint32_t stable_id, uint64_t generation,
                                              uint32_t faulted) noexcept {
        if (!ctx) return;
        try {
            static_cast<Bridge*>(ctx)->core_.record_dynamic_call(stable_id, generation, faulted != 0);
        } catch (...) {
        }
    }

    static KilnResult KILN_CALL freeze_dynamic(void* ctx, uint32_t stable_id, uint64_t generation,
                                               uint32_t state) noexcept {
        if (!ctx) return KILN_ERR_INVALID_ARGUMENT;
        try {
            return static_cast<Bridge*>(ctx)->core_.freeze_dynamic(stable_id, generation, state);
        } catch (...) {
            return KILN_ERR_INTERNAL;
        }
    }

    static KilnResult KILN_CALL retire_dynamic(void* ctx, uint32_t stable_id, uint64_t generation) noexcept {
        if (!ctx) return KILN_ERR_INVALID_ARGUMENT;
        try {
            return static_cast<Bridge*>(ctx)->core_.retire_dynamic(stable_id, generation);
        } catch (...) {
            return KILN_ERR_INTERNAL;
        }
    }

    static KilnResult KILN_CALL invoke_dynamic_sub(void* ctx, uint32_t stable_id, uint64_t generation,
                                                   KilnHandle sub_handle, KilnGameFuncCall* call,
                                                   DynamicOrigFn orig_fn, void* orig_ctx,
                                                   KilnDynamicInvokeOut* out) noexcept {
        if (!ctx || !call || !out) return KILN_ERR_INVALID_ARGUMENT;
        try {
            return static_cast<Bridge*>(ctx)->core_.invoke_dynamic_sub(stable_id, generation, sub_handle, call,
                                                                       orig_fn, orig_ctx, out);
        } catch (...) {
            return KILN_ERR_INTERNAL;
        }
    }

    static KilnResult KILN_CALL disable_dynamic_sub(void* ctx, uint32_t stable_id, uint64_t generation,
                                                    KilnHandle sub_handle, uint32_t phase) noexcept {
        if (!ctx) return KILN_ERR_INVALID_ARGUMENT;
        try {
            return static_cast<Bridge*>(ctx)->core_.disable_dynamic_sub(stable_id, generation, sub_handle, phase);
        } catch (...) {
            return KILN_ERR_INTERNAL;
        }
    }

    static KilnResult KILN_CALL read_entry_text(void* ctx, uint32_t stable_id, uint32_t field,
                                                char* buf, size_t cap, size_t* out_len) noexcept {
        if (!ctx) return KILN_ERR_INVALID_ARGUMENT;
        try {
            return static_cast<Bridge*>(ctx)->core_.read_entry_text(stable_id, field, buf, cap, out_len);
        } catch (...) {
            return KILN_ERR_INTERNAL;
        }
    }

    static uint32_t KILN_CALL derive_stable_id(void* ctx, KilnStr id) noexcept {
        if (!ctx || !id.ptr || id.len == 0) return 0u;
        try {
            return static_cast<Bridge*>(ctx)->core_.derive_dynamic_id(std::string_view(id.ptr, id.len));
        } catch (...) {
            return 0u;
        }
    }

public:
    Bridge(GameFunctionsCore& core, bool (*managed)(KilnOwner)) : core_(core), managed_(managed) {}
    Bridge(const Bridge&) = delete;
    Bridge& operator=(const Bridge&) = delete;

    const KilnGameFunctionsHostApi table{
        {sizeof(KilnGameFunctionsHostApi), KILN_GAME_FUNCTIONS_HOST_VERSION},
        this,
        &publish_dynamic,
        &sync_dynamic,
        &record_dynamic_call,
        &freeze_dynamic,
        &retire_dynamic,
        &invoke_dynamic_sub,
        &disable_dynamic_sub,
        &read_entry_text,
        &derive_stable_id,
    };
};

}  // namespace kiln::gate::dynamic_host
