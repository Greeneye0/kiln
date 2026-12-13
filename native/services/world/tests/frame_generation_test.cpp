// SPDX-License-Identifier: MIT
// Exercise the frame binder's real lookup against the world service's owner epoch rules.
#include "../ecs_epochs.h"
#include "../gate_frame.cpp"
#include <cassert>

namespace kw {
KilnOwner g_owner = 7;
ecs::OwnerEpochs epochs;
bool reads = false;
bool ecs_prod_available() { return reads; }
KilnResult lifetime_current(KilnEntity id, uint32_t* generation) {
    return lifetime::ledger().lookup(42, id, 0, generation) == lifetime::Answer::Enrolled
        ? KILN_OK : KILN_ERR_UNAVAILABLE;
}
bool exists(KilnEntity) { return true; }

KilnResult KILN_CALL t_entity_open(KilnOwner owner, uint64_t epoch, uint32_t kind, uint64_t, KilnEntity id, KilnObjectRef* out) {
    assert(kind == KILN_WORLD_SERVER && id == 1024);
    if (owner && epochs.open(owner, epoch) != epoch) return KILN_ECS_ERR_STALE;
    lifetime::ledger().lookup(42, id, 0, &out->generation);
    return KILN_OK;
}

KilnResult core_entity_open(uint64_t world, KilnEntity id, KilnObjectRef* out) {
    return t_entity_open(0, 0, KILN_WORLD_SERVER, world, id, out);
}
}

int main() {
    using namespace kw;
    auto& ledger = lifetime::ledger();
    assert(f_generation(nullptr, 1024) == 1);  // legacy fallback without incarnation coverage
    ledger.start(8);
    assert(!f_generation(nullptr, 1024));
    ledger.inserted(42, 1024, 111, true);
    assert(f_generation(nullptr, 1024) == 9);
    reads = true;
    assert(f_generation(nullptr, 1024) == 9);
    // An attachment or rider check opens the same entity under kiln.world's own epoch.
    KilnObjectRef ref{};
    assert(t_entity_open(g_owner, g_owner, KILN_WORLD_SERVER, 0, 1024, &ref) == KILN_OK);
    assert(f_generation(nullptr, 1024) == 9);
    ledger.retiring(42, 1024, 111);
    assert(!f_generation(nullptr, 1024));
    ledger.inserted(42, 1024, 111, true);
    assert(f_generation(nullptr, 1024) == 10);
    reads = false;
    assert(f_generation(nullptr, 1024) == 10);
    ledger.suspend("observer stopped");
    assert(!f_generation(nullptr, 1024));
    std::puts("Frame generations survive attachment reads and distinguish reused IDs");
}
