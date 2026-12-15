// SPDX-License-Identifier: MIT
// gate: binder translation (process-private synthetic action adapter, no executable access)
// One permanent site with an immutable descriptor. No address, signature lookup, public
// service or installer. Only the controlled fixture host can supply an original action.
#pragma once
#include <cstdint>
#include <memory>
#include <string_view>
#include "services/kiln_gate_functions.h"

namespace kiln::hooks::timing { struct Counter; }

namespace kiln::gate {
class CommunitySite {
public:
    using Action = void(*)(void*, uint32_t);
    using Fault = void(*)(void*, KilnOwner, unsigned);
    using Capture = void(*)(void*);
    struct Input { uint32_t item, amount; };
    using Function = uint32_t(*)(void*, Input);
    enum class Status { Ok, Unsupported, Invalid, Closed, Denied, WrongThread, Recursive, Interrupted, Cancelled };
    struct Result {
        Status status;
        uint32_t value = 0;
        uint64_t generation = 0;
    };
    // Issued by the loader after tier and mapping checks. The lease also validates
    // that exact consumer, provider, subscription and world at point of use.
    struct Lease {
        void* context;
        bool (*enter)(void*) noexcept;
        void (*exit)(void*) noexcept;
        void (*destroy)(void*) noexcept;
    };
    struct Observer {
        void* context;
        int32_t (*notify)(void*, uint32_t);  // exactly 1 for success, including a skipped closed grant
        void (*destroy)(void*);             // exactly once after successful transfer and last reader
        void (*disabled)(void*);            // only on owner fault, after closing all affected rights
    };
    static constexpr uint32_t edit_arguments = 1u << 16; // Private opt-in in addition to BEFORE.
    static constexpr uint32_t observe_amount = 1u << 17;
    static constexpr uint32_t edit_amount = 1u << 18;
    static constexpr uint32_t before_limit = 256;
    struct Edit { Input input; uint32_t cancel, value; };
    struct Outcome { Input input; uint32_t flags, value; };
    using Before = int32_t(*)(void*, Edit*);
    using Final = int32_t(*)(void*, const Outcome*);
    using Override = int32_t(*)(void*, Input, KilnHandle original, uint32_t* value);
    using Tap = int32_t(*)(void*, Input, uint32_t* proposed_amount); // null on read-only visits
    struct Handler {
        Lease lease;
        void (*disabled)(void*);
        Before before;
        Final finish;
        uint32_t rights;
        Override replace = nullptr;
    };

    // Optional host accounting, resolved at registration from v1's owner and target
    // labels. The host keeps each returned counter alive until the site has drained.
    // This isolated fixture records steady-clock nanoseconds in its own counters.
    using Account = hooks::timing::Counter* (*)(void*, std::string_view, std::string_view) noexcept;
    CommunitySite(void* context, Action original, Fault fault, Account account = nullptr);
    CommunitySite(void* context, Function original, Fault fault, uint32_t modes, Account account = nullptr);
    ~CommunitySite();
    CommunitySite(const CommunitySite&) = delete;
    CommunitySite& operator=(const CommunitySite&) = delete;

    // The loader serializes a stage/commit group. A nonzero result transfers ownership,
    // never grants readiness. Closing a right always takes effect before publication.
    KilnHandle stage(KilnOwner owner, int32_t priority, Observer observer);
    KilnHandle stage_handler(KilnOwner owner, int32_t priority, Handler handler);
    KilnHandle stage_pair(KilnOwner owner, int32_t priority, Handler before, Handler cleanup);
    KilnHandle stage_tap(KilnOwner owner, int32_t priority, Lease lease, Tap visit, bool edit, void (*disabled)(void*));
    KilnHandle stage_call(KilnOwner owner, Lease lease);
    bool close(KilnOwner owner, KilnHandle ticket);
    uint64_t publish();
    bool ready(KilnOwner owner, KilnHandle ticket) const;

    // Returns the immutable generation actually captured. The last arguments are test seams.
    uint64_t dispatch(uint32_t value, bool no_slot = false, void* context = nullptr, Capture after_capture = nullptr);
    Result call(KilnOwner owner, KilnHandle ticket, Input input, bool no_slot = false, void* context = nullptr,
                Capture after_capture = nullptr);
    Result original(KilnOwner owner, KilnHandle token) noexcept;
    Result sample(Input input, bool no_slot = false, void* context = nullptr, Capture after_capture = nullptr);
private:
    KilnHandle stage_entry(KilnOwner owner, int32_t priority, uint32_t phase, Observer observer, Handler handler,
                           const Handler* cleanup = nullptr);
    Result execute(KilnOwner owner, KilnHandle ticket, Input input, bool no_slot, void* context, Capture after_capture);
    struct State;
    std::unique_ptr<State> state_;
};
} // namespace kiln::gate
