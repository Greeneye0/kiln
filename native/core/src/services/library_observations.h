// SPDX-License-Identifier: MIT
// Private host projection over the existing GameFunctionsCore dispatcher.
// The caller supplies no target, operation, argument index, or native layout.
#pragma once

#include <bit>
#include <cstdint>
#include <memory>
#include <string_view>

#include "../gate_functions_schema.g.h"
#include "game_functions_core.h"

namespace kiln::gate::library_observations {

// Bind to the generated catalog by name. A generator or signature change
// must be reconciled here before a different value can cross the bridge.
constexpr uint32_t weather_id() noexcept {
    using namespace functions_schema;
    for (uint32_t i = 0; i < kFunctionCount; ++i) {
        const auto& f = kFunctions[i];
        if (std::string_view(f.id) != "weather.sampleAt") continue;
        const auto& sig = kSigs[i];
        if (!(f.side & KILN_GF_SIDE_SERVER) || f.thread != KILN_GF_THREAD_SERVER_TICK ||
            f.stability != KILN_GF_STABILITY_ADVANCED || !(f.modes & KILN_GF_MODE_OBSERVE) ||
            std::string_view(f.capability) != "weather.sample" || f.param_count != 4 || f.stack_args ||
            f.sret || sig.sret || sig.argc != 4 || sig.ret_kind != KILN_SIG_PTR) return 0;
        for (uint32_t p = 0; p < 3; ++p)
            if (sig.args[p].kind != KILN_SIG_PTR || sig.args[p].size != sizeof(void*)) return 0;
        const auto& now = sig.args[3];
        return std::string_view(now.name.ptr, now.name.len) == "now" &&
               now.kind == KILN_SIG_S64 && now.size == sizeof(int64_t) ? f.stable_id : 0;
    }
    return 0;
}
inline constexpr uint32_t weather = weather_id();
static_assert(weather != 0, "Review the library timestamp projection after a catalog change");

using Receive = int(KILN_CALL*)(void*, int64_t);
using Release = void(KILN_CALL*)(void*);
struct Table {
    KilnServiceHeader header;
    uint32_t projection, reserved;
    void* context;
    uint32_t(KILN_CALL* available)(void*);
    KilnHandle(KILN_CALL* stage)(void*, KilnOwner, int32_t, void*, Receive, Release, Release);
    int(KILN_CALL* ready)(void*, KilnOwner, KilnHandle);
    void(KILN_CALL* close)(void*, KilnOwner, KilnHandle);
};
// kiln-game-value: not a game value: Kiln's private service ABI shared with NativeLibraryObservations.Table.
static_assert(sizeof(Table) == 56 && offsetof(Table, context) == 16 && offsetof(Table, close) == 48);

class Bridge {
    GameFunctionsCore& core_;
    bool (*managed_)(KilnOwner);
    bool (*server_tick_)();
    struct Subscription {
        Bridge* bridge;
        KilnOwner owner;
        void* target;
        Receive receive;
        Release disabled, release;
    };

    static void KILN_CALL release(void* value) noexcept {
        std::unique_ptr<Subscription> sub(static_cast<Subscription*>(value));
        sub->release(sub->target);
    }
    static void KILN_CALL disabled(KilnHandle, void* value) noexcept {
        const auto& sub = *static_cast<Subscription*>(value);
        sub.disabled(sub.target);
    }
    static void KILN_CALL receive(KilnGameFuncCall* call, void* value) {
        const auto& sub = *static_cast<Subscription*>(value);
        if (!call || call->size < sizeof(*call) || !call->frame || call->func_id != weather ||
            !sub.bridge->server_tick_() || !ready(sub.bridge, sub.owner, call->handle)) return;
        // Only the scalar argument declared above is copied. No pointer,
        // return slot or original-call control is available to the subscriber.
        const auto now = std::bit_cast<int64_t>(call->frame->gpr[3]);
        if (sub.receive(sub.target, now) != 1)
            sub.bridge->core_.observer_fault(weather, sub.owner, call->handle, &receive);
    }

    static uint32_t KILN_CALL available(void* context) noexcept {
        return static_cast<Bridge*>(context)->core_.observer_available(weather) ? weather : 0;
    }
    static KilnHandle KILN_CALL stage(void* context, KilnOwner owner, int32_t priority, void* target,
                                      Receive value, Release disable, Release destroy) noexcept {
        auto& self = *static_cast<Bridge*>(context);
        KilnHandle ticket = 0;
        if (!target || !value || !disable || !destroy || !owner || !available(context)) return 0;
        try {
            if (!self.managed_(owner)) return 0;
            auto sub = std::make_unique<Subscription>(Subscription{&self, owner, target, value, disable, destroy});
            KilnGameFuncSubDesc desc{};
            desc.size = sizeof(desc);
            desc.func_id = weather;
            desc.phase = KILN_GF_PHASE_OBSERVE;
            desc.priority = priority;
            desc.flags = KILN_GF_SUB_CHECKED;
            desc.destroy_user = &release;
            desc.on_disabled = &disabled;
            if (self.core_.subscribe_observer(owner, &desc, &receive, sub.get(), &ticket) != KILN_OK) return 0;
            sub.release();  // the native plan retires this exact callback after its last reader
        } catch (...) { return 0; }
        return ticket;
    }
    static int KILN_CALL ready(void* context, KilnOwner owner, KilnHandle ticket) noexcept {
        auto& self = *static_cast<Bridge*>(context);
        return self.core_.observer_ready(weather, owner, ticket, &receive) ? 1 : 0;
    }
    static void KILN_CALL close(void* context, KilnOwner owner, KilnHandle ticket) noexcept {
        auto& self = *static_cast<Bridge*>(context);
        self.core_.close_observer(weather, owner, ticket, &receive);
    }

public:
    Bridge(GameFunctionsCore& core, bool (*managed)(KilnOwner), bool (*server_tick)())
        : core_(core), managed_(managed), server_tick_(server_tick) {}
    Bridge(const Bridge&) = delete;
    Bridge& operator=(const Bridge&) = delete;
    const Table table{{sizeof(Table), 1}, 1, 0, this, &available, &stage, &ready, &close};
};

}  // namespace kiln::gate::library_observations
