// SPDX-License-Identifier: MIT
// Built only by the portable integration fixture. The synthetic action increments a counter.
// No catalog lookup, executable mapping, live installation or public ABI.
#include "services/community_observations.h"
#include <atomic>
#include <cstdint>

namespace {
using kiln::gate::CommunityObservations;
struct Fixture {
    std::atomic<uint32_t> originals{0};
    std::atomic<uint32_t> faults{0};
    CommunityObservations site{
        this,
        [](void* ctx, uint32_t) { ++static_cast<Fixture*>(ctx)->originals; },
        [](void* ctx, KilnOwner, unsigned) { ++static_cast<Fixture*>(ctx)->faults; }
    };
};
}

extern "C" {
Fixture* fixture_make() { return new Fixture; }
void fixture_drop(Fixture* f) { delete f; }
uint32_t fixture_originals(Fixture* f) { return f->originals.load(); }
uint32_t fixture_faults(Fixture* f) { return f->faults.load(); }
uint64_t fixture_stage(Fixture* f, uint64_t owner, int32_t priority, void* cookie,
                       int32_t (*notify)(void*, uint32_t), void (*destroy)(void*), void (*disabled)(void*)) {
    return f->site.stage(owner, priority, {cookie, notify, destroy, disabled});
}
uint64_t fixture_publish(Fixture* f) { return f->site.publish(); }
int32_t fixture_ready(Fixture* f, uint64_t owner, uint64_t ticket) { return f->site.ready(owner, ticket); }
int32_t fixture_close(Fixture* f, uint64_t owner, uint64_t ticket) { return f->site.close(owner, ticket); }
uint64_t fixture_dispatch(Fixture* f, uint32_t value, void* state, void (*captured)(void*)) {
    return f->site.dispatch(value, false, state, captured);
}
}
