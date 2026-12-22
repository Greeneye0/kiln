// SPDX-License-Identifier: MIT
#include "rider_airborne.h"

#include "world_internal.h"
#include "wraps.h"

#include <atomic>

namespace kw::airborne {
namespace {

Book book;  // server tick thread
std::atomic<uint32_t> switches{KILN_WORLD_RIDING_CARRY | KILN_WORLD_RIDING_FLIGHT};

bool gone(KilnEntity body, uint32_t incarnation) {
    KilnObjectRef ref{};
    ref.size = sizeof ref;
    const auto result = core_entity_open(game_world_session(KILN_WORLD_SERVER), body, &ref);
    return entity_replaced(result, ref, incarnation);
}

const KilnWorldAirborneInternalApi api{
    {sizeof(KilnWorldAirborneInternalApi), KILN_WORLD_AIRBORNE_INTERNAL_VERSION}, &set, &riding};

}  // namespace

KilnResult KILN_CALL set(KilnEntity body, uint32_t incarnation, uint32_t in_air) {
    if (!g_api->on_tick_thread() || in_program()) return KILN_ERR_WRONG_THREAD;
    if (!body || !incarnation || in_air > 1) return KILN_ERR_INVALID_ARGUMENT;
    book.set(body, incarnation, in_air != 0, &gone);
    return KILN_OK;
}

uint32_t KILN_CALL riding() { return switches.load(std::memory_order_acquire); }

bool in_air(KilnEntity body, uint32_t incarnation) { return book.in_air(body, incarnation); }

void set_riding(uint32_t bits) { switches.store(bits, std::memory_order_release); }

void world_stopping() { book.clear(); }

void publish() {
    if (g_api->register_service(g_owner, kstr(KILN_WORLD_AIRBORNE_INTERNAL_SERVICE), &api) != KILN_OK)
        KW_W("kiln.internal.world.airborne was not published: a ride that ends in the air is placed as on the ground, "
             "and ridden flight stays off");
}

}  // namespace kw::airborne
