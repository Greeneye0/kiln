// SPDX-License-Identifier: MIT
// gate: binder translation (process-private synthetic observation adapter, no executable access)
// One permanent site with an immutable descriptor. This private prototype has no address,
// signature lookup, public service, direct-call mode or installer. An admitted host owns the
// site until process drain. Only the controlled fixture host supplies a synthetic Action.
#pragma once
#include <cstdint>
#include <memory>
#include "services/kiln_gate_functions.h"

namespace kiln::gate {
class CommunityObservations {
public:
    using Action = void(*)(void*, uint32_t);
    using Fault = void(*)(void*, KilnOwner, unsigned);
    using Capture = void(*)(void*);
    struct Observer {
        void* context;
        int32_t (*notify)(void*, uint32_t);  // exactly 1 for success, including a skipped closed grant
        void (*destroy)(void*);             // exactly once after successful transfer and last reader
        void (*disabled)(void*);            // only on owner fault, after closing all affected rights
    };

    CommunityObservations(void* context, Action original, Fault fault);
    ~CommunityObservations();
    CommunityObservations(const CommunityObservations&) = delete;
    CommunityObservations& operator=(const CommunityObservations&) = delete;

    // The loader serializes a stage/commit group. A nonzero result transfers ownership,
    // never grants readiness. Closing a right always takes effect before publication.
    KilnHandle stage(KilnOwner owner, int32_t priority, Observer observer);
    bool close(KilnOwner owner, KilnHandle ticket);
    uint64_t publish();
    bool ready(KilnOwner owner, KilnHandle ticket) const;

    // Returns the immutable generation actually captured. The last arguments are test seams.
    uint64_t dispatch(uint32_t value, bool no_slot = false, void* context = nullptr, Capture after_capture = nullptr);
private:
    struct State;
    std::unique_ptr<State> state_;
};
} // namespace kiln::gate
