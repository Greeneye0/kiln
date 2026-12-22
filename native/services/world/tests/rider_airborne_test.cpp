// SPDX-License-Identifier: MIT
// kiln.internal.world.airborne: which creatures are in the air, and the riding switches.
#include "../rider_airborne.h"
#include "../world_internal.h"
#include "../wraps.h"

#undef NDEBUG
#include <cassert>
#include <cstdarg>
#include <cstdio>
#include <set>
#include <string>
#include <string_view>

namespace {

bool on_tick = true;
uint32_t inside_program = 0;
std::set<KilnEntity> despawned;  // bodies core_entity_open no longer finds
const void* published = nullptr;
std::string published_name;

bool KILN_CALL on_tick_thread() { return on_tick; }
KilnResult KILN_CALL register_service(KilnOwner, KilnStr name, const void* table) {
    published_name.assign(name.ptr, name.len);
    published = table;
    return KILN_OK;
}
KilnApi make_api() {
    KilnApi api{};
    api.size = sizeof api;
    api.on_tick_thread = &on_tick_thread;
    api.register_service = &register_service;
    return api;
}
const KilnApi fake_api = make_api();

}  // namespace

namespace kw {
const KilnApi* g_api = &fake_api;
KilnOwner g_owner = 1;
void logf(int, const char*, ...) {}
uint64_t KILN_CALL game_world_session(uint32_t) { return 11; }
uint32_t KILN_CALL in_program() { return inside_program; }
KilnResult core_entity_open(uint64_t, KilnEntity entity, KilnObjectRef* out) {
    if (despawned.count(entity)) return KILN_ERR_NOT_FOUND;
    out->generation = 1;
    return KILN_OK;
}
}  // namespace kw

int main() {
    using namespace kw::airborne;
    const auto never_gone = [](KilnEntity, uint32_t) { return false; };
    {
        Book book;
        assert(!book.in_air(5, 1));  // never told: on the ground
        book.set(5, 1, true, never_gone);
        assert(book.in_air(5, 1) && !book.in_air(6, 1));
        assert(!book.in_air(5, 2));  // a new creature with the same ID starts on the ground
        book.set(5, 2, false, never_gone);  // a late word about another body changes nothing
        assert(book.in_air(5, 1));
        book.set(5, 1, false, never_gone);
        assert(!book.in_air(5, 1) && !book.size());
        book.set(5, 1, true, never_gone);
        book.set(5, 2, true, never_gone);
        assert(book.in_air(5, 2) && !book.in_air(5, 1) && book.size() == 1);
        book.clear();
        assert(!book.in_air(5, 2) && !book.size());
    }
    {
        // A creature that disappears in the air is not told again. It is dropped once the book is full.
        Book book;
        for (KilnEntity body = 1; body <= Book::SweepAt; ++body) book.set(body, 1, true, never_gone);
        assert(book.size() == Book::SweepAt && book.in_air(1, 1));
        book.set(1000, 1, true, [](KilnEntity body, uint32_t) { return body % 2 == 0; });
        assert(book.size() == Book::SweepAt / 2 + 1 && !book.in_air(2, 1) && book.in_air(3, 1) && book.in_air(1000, 1));
    }
    publish();
    assert(published && published_name == KILN_WORLD_AIRBORNE_INTERNAL_SERVICE);
    const auto* table = static_cast<const KilnWorldAirborneInternalApi*>(published);
    assert(table->header.size == sizeof *table && table->header.version == KILN_WORLD_AIRBORNE_INTERNAL_VERSION);
    assert(table->set(0, 1, 1) == KILN_ERR_INVALID_ARGUMENT && table->set(5, 0, 1) == KILN_ERR_INVALID_ARGUMENT &&
           table->set(5, 1, 2) == KILN_ERR_INVALID_ARGUMENT);
    on_tick = false;
    assert(table->set(5, 1, 1) == KILN_ERR_WRONG_THREAD);
    on_tick = true;
    inside_program = 1;
    assert(table->set(5, 1, 1) == KILN_ERR_WRONG_THREAD);
    inside_program = 0;
    assert(!in_air(5, 1));
    assert(table->set(5, 1, 1) == KILN_OK && in_air(5, 1) && !in_air(5, 2));
    assert(table->set(5, 1, 0) == KILN_OK && !in_air(5, 1));
    assert(table->set(5, 1, 1) == KILN_OK);
    world_stopping();
    assert(!in_air(5, 1));  // forgotten with the world
    // The riding switches: both on until kiln.world has read kiln.json.
    assert(table->riding() == (KILN_WORLD_RIDING_CARRY | KILN_WORLD_RIDING_FLIGHT));
    set_riding(KILN_WORLD_RIDING_CARRY);
    assert(table->riding() == KILN_WORLD_RIDING_CARRY);
    std::puts("PASS rider airborne: per creature and incarnation, forgotten with the world, riding switches");
    return 0;
}
