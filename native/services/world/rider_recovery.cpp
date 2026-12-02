// SPDX-License-Identifier: MIT
#include "attachment_safety.h"
#include "rider_fall_internal.h"
#include "rider_recovery_destinations.h"
#include "world_internal.h"
#include "wraps.h"

#include <string_view>

namespace kw {
namespace {

using recover::Destination;
using recover::Key;
using recover::Live;

recover::Recovery recovery;
uint32_t last_clock = 0;

KilnStr ks(std::string_view name) { return {name.data(), name.size()}; }

template <typename T>
const T* table(std::string_view name, uint32_t version) {
    const auto* p = static_cast<const T*>(g_api->service(ks(name), version));
    return p && p->header.size >= sizeof(T) ? p : nullptr;
}

Key of(const KilnAttachmentKey& key) {
    return {key.entity, key.generation, key.world, key.player_session};
}

KilnAttachmentKey of(const Key& key) {
    return {key.child, key.generation, key.world, key.player_session};
}

struct Frame {
    const RiderRecoveryDestinationsApi* destinations;
    const KilnRiderFallApi* fall;

    bool present() const {
        return fall && fall->begin && fall->valid && fall->release && destinations && destinations->seat &&
            destinations->live && destinations->qualified && destinations->can_place && destinations->place &&
            destinations->settled && destinations->placement_refused && destinations->terminal;
    }
    bool qualified(const Key& key) const {
        const auto rider = of(key);
        return destinations->qualified(&rider);
    }
    Live live(const Key& key) const {
        if (game_world_session(KILN_WORLD_SERVER) != key.world) return Live::WorldEnded;
        const auto rider = of(key);
        return destinations->live(&rider);
    }
    KilnHandle acquire(const Key& key) const {
        KilnHandle protection = 0;
        return fall->begin(key.world, key.child, key.generation, key.player_session, &protection) == KILN_OK
            ? protection : 0;
    }
    bool protected_now(KilnHandle protection) const { return fall->valid(protection); }
    void release(KilnHandle protection) const { fall->release(protection); }
    bool can_place(const Key& key, Destination route, uint32_t clock) const {
        const auto rider = of(key);
        return destinations->can_place(&rider, route, clock);
    }
    bool place(const Key& key, Destination route, uint32_t clock, KilnHandle protection) const {
        const auto rider = of(key);
        return destinations->place(&rider, route, clock, protection);
    }
    bool settled(const Key& key) const {
        const auto rider = of(key);
        return destinations->settled(&rider);
    }
    bool placement_refused(const Key& key) const {
        const auto rider = of(key);
        return destinations->placement_refused(&rider);
    }
    bool terminal(const Key& key, bool detached) const {
        const auto rider = of(key);
        return destinations->terminal(&rider, detached);
    }
};

Frame frame() {
    return {
        table<RiderRecoveryDestinationsApi>(kRiderRecoveryDestinationsService, kRiderRecoveryDestinationsVersion),
        table<KilnRiderFallApi>(KILN_RIDER_FALL_SERVICE, KILN_RIDER_FALL_VERSION),
    };
}

bool providers_present(const Frame& game, uint32_t clock) {
    if (game.present()) return true;
    if (recovery.provider_lost(clock))
        KW_E("rider recovery: provider lost; revoking carry authority and retaining current protection");
    return false;
}

bool now(KilnTickInfo& tick) {
    tick.size = sizeof tick;
    return g_api->tick_info(&tick) == KILN_OK && tick.world_kind == KILN_WORLD_SERVER && tick.step != 0;
}

bool edge() { return g_api->on_tick_thread() && !in_program(); }

KilnResult KILN_CALL begin(KilnOwner, KilnHandle relation, const KilnAttachmentRequest* req, KilnHandle* result) {
    if (!req || !result || req->size < sizeof *req) return KILN_ERR_INVALID_ARGUMENT;
    *result = 0;
    if (!edge()) return KILN_ERR_WRONG_THREAD;
    auto game = frame();
    if (!providers_present(game, last_clock) || !game.destinations->seat(req)) return KILN_ERR_UNAVAILABLE;
    *result = recovery.begin(of(req->child), relation, game);
    return *result ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

bool KILN_CALL valid(KilnHandle token) { return recovery.worker_valid(token); }

bool KILN_CALL update(KilnHandle token, const KilnAttachmentRequest* req) {
    if (!edge() || !req || req->size < sizeof *req || !recovery.owns(token, of(req->child))) return false;
    auto game = frame();
    return providers_present(game, last_clock) && recovery.valid(token, game) && game.destinations->seat(req);
}

KilnResult KILN_CALL prepare_end(KilnHandle token, uint32_t reason) {
    if (!edge()) return KILN_ERR_WRONG_THREAD;
    KilnTickInfo tick{};
    const bool forced = reason != KILN_ATTACH_VOLUNTARY;
    auto game = frame();
    const bool clock_ready = now(tick);
    const auto clock = clock_ready ? tick.clock : last_clock;
    const bool present = providers_present(game, clock);
    if (!forced && (!clock_ready || !present)) return KILN_ERR_UNAVAILABLE;
    return recovery.prepare(token, forced, clock, game) ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

void KILN_CALL complete_end(KilnHandle token, uint32_t) {
    if (edge()) recovery.detached(token);
}

void KILN_CALL pre(const KilnTickInfo* tick, void*) {
    if (!tick || tick->world_kind != KILN_WORLD_SERVER) return;
    last_clock = tick->clock;
    if (recovery.empty()) return;
    auto game = frame();
    if (!providers_present(game, tick->clock)) return;
    const bool already_faulted = recovery.faulted();
    recovery.tick(tick->clock, game);
    if (!already_faulted && recovery.faulted())
        KW_E("rider recovery: terminal contract failed; retaining current protection and holding new mortal carry");
}

void KILN_CALL world_event(const KilnWorldEvent* event, void*) {
    if (event && event->kind == KILN_WORLD_SERVER && event->event == KILN_WORLD_STOPPING)
        recovery.world_stopped();
}

constexpr KilnAttachmentSafetyApi safety{
    {sizeof(KilnAttachmentSafetyApi), KILN_ATTACHMENT_SAFETY_VERSION}, &begin, &valid, &update, &prepare_end, &complete_end,
};

} // namespace

void rider_recovery_ready() {
    KilnHandle tick = 0, world = 0;
    if (!g_api->subscribe_world || g_api->subscribe_world(g_owner, &world_event, nullptr, &world) != KILN_OK) return;
    if (g_api->subscribe_tick(g_owner, KILN_TICK_PRE, &pre, nullptr, &tick) != KILN_OK) {
        g_api->unsubscribe(world);
        return;
    }
    if (g_api->register_service(g_owner, ks(KILN_ATTACHMENT_SAFETY_SERVICE), &safety) != KILN_OK) {
        g_api->unsubscribe(tick);
        g_api->unsubscribe(world);
        return;
    }
    if (!frame().present()) KW_I("rider recovery: mortal carry is held until fall protection and same-realm terminal placement are qualified");
}

} // namespace kw
