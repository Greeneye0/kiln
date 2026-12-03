// SPDX-License-Identifier: MIT
// The production rider recovery provider (rider_recovery_provider.cpp) over fake landing checks and a fake server step.
// The fakes keep the landing contract (rider_landing.h): check() stamps the candidate with the current step, a guarded
// move is accepted only on that step or the next one, one move is in flight at a time, and the result arrives on a
// later step.
#include "../rider_landing.h"
#include "../rider_landing_checks.h"
#include "../rider_recovery_destinations.h"
#include "../world_internal.h"
#include "../wraps.h"

#include <cassert>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <deque>
#include <string_view>

namespace kw {
void rider_recovery_provider_ready();
void rider_recovery_provider_stop();
}

namespace {

uint64_t step = 100;
const RiderRecoveryDestinationsApi* provider = nullptr;

bool KILN_CALL on_tick_thread() { return true; }
KilnResult KILN_CALL tick_info(KilnTickInfo* out) {
    out->world_kind = KILN_WORLD_SERVER;
    out->step = step;
    out->clock = static_cast<uint32_t>(step * 2);
    return KILN_OK;
}
const void* KILN_CALL service(KilnStr, uint32_t) { return nullptr; }
KilnResult KILN_CALL register_service(KilnOwner, KilnStr name, const void* table) {
    if (std::string_view(name.ptr, name.len) == kRiderRecoveryDestinationsService)
        provider = static_cast<const RiderRecoveryDestinationsApi*>(table);
    return KILN_OK;
}

KilnApi make_api() {
    KilnApi api{};
    api.size = sizeof api;
    api.on_tick_thread = &on_tick_thread;
    api.tick_info = &tick_info;
    api.service = &service;
    api.register_service = &register_service;
    return api;
}
const KilnApi api = make_api();

// ---- the fake landing ----
struct Flight {
    uint64_t ticket = 0;
    uint64_t submitted = 0;
    KilnTeleportFn result = nullptr;
    void* user = nullptr;
    bool abandoned = false;
};
Flight flight;
uint64_t next_ticket = 1;
uint32_t moves = 0;                       // stock displacements that happened
std::deque<kw::landing::Verdict> slab;    // slab_support answers in order (then Clear)
kw::landing::Verdict check_answer = kw::landing::Verdict::Clear;
bool voxel_support = true;
const char* refusal = "";                 // last_refusal()
bool refuse_next = false;                 // the next final revalidation refuses with `refusal`
kw::landing::Verdict verify_answer = kw::landing::Verdict::Clear;
const char* verify_why = "NotGrounded";   // why a Pending verification waits

// One server step: a move in flight is revalidated and either moves the rider or is refused, then reported.
void advance() {
    ++step;
    if (!flight.ticket || step < flight.submitted + 2) return;
    KilnTeleportResult r{};
    r.size = sizeof r;
    r.request = flight.ticket;
    // The final revalidation refuses an abandoned flight (and anything the fixture says to refuse).
    const bool moved = !flight.abandoned && !refuse_next;
    if (flight.abandoned) refusal = "Abandoned";
    refuse_next = false;
    r.status = moved ? KILN_TELEPORT_MOVED : KILN_TELEPORT_FAILED;
    if (moved) ++moves, refusal = "";
    const auto callback = flight.result;
    void* user = flight.user;
    flight = {};
    callback(&r, user);
}

}  // namespace

namespace kw {
const KilnApi* g_api = &api;
KilnOwner g_owner = 7;
Layout L;
Features F;
void logf(int, const char* fmt, ...) { (void)fmt; }
bool seh_copy(void* out, const void* source, size_t size) {
    std::memcpy(out, source, size);
    return true;
}
KilnResult core_entity_open(uint64_t, KilnEntity, KilnObjectRef*) { return KILN_ERR_UNAVAILABLE; }
const void* component(KilnEntity, uint32_t, uint32_t*) { return nullptr; }
int64_t m_to_fixed(double m) { return static_cast<int64_t>(std::llround(m * 4294967296.0)); }
uint64_t KILN_CALL game_world_session(uint32_t) { return 11; }
uint32_t KILN_CALL in_program() { return 0; }

namespace landing {
bool rider_position(const KilnAttachmentKey&, KilnVec3* at) {
    *at = {100.0, 50.0, 100.0};
    return true;
}
Verdict ground(const KilnAttachmentKey&, const KilnVec3& from, double, double* hit, const char**) {
    *hit = from.y - 0.5 - kGroundGap;
    return Verdict::Clear;
}
Verdict check(Candidate& c, const char** why) {
    *why = check_answer == Verdict::Clear ? "" : "Blocked";
    if (check_answer != Verdict::Clear) return check_answer;
    c.step = step;
    c.realm = 0;
    c.voxel_support = voxel_support;
    return Verdict::Clear;
}
Verdict slab_support(Candidate& c, const char** why) {
    auto v = Verdict::Clear;
    if (!slab.empty()) v = slab.front(), slab.pop_front();
    *why = v == Verdict::Pending ? "VolumeBudget" : "";
    if (v == Verdict::Clear) c.prop_support = true;
    return v;
}
bool pad_near(const KilnAttachmentKey&, Candidate*, const char** why) {
    *why = "NoSpawnPad";
    return false;
}
// rider_landing.cpp move(): one flight at a time, and only on the step of the candidate's complete check or the next.
KilnResult move(const Candidate& c, uint64_t protection, KilnTeleportFn callback, void* user, uint64_t* ticket) {
    *ticket = 0;
    if (!protection || !callback) return KILN_ERR_INVALID_ARGUMENT;
    if (flight.ticket || !check_fresh(step, c.step)) return KILN_ERR_UNAVAILABLE;
    flight = {next_ticket++, step, callback, user, false};
    refusal = "";
    *ticket = flight.ticket;
    return KILN_OK;
}
bool moving() { return flight.ticket != 0; }
const char* last_refusal() { return refusal; }
Verdict verify(const KilnAttachmentKey&, const Candidate*, const char** why, Probe* probe) {
    if (probe) *probe = {};
    *why = verify_answer == Verdict::Pending ? verify_why : "";
    return verify_answer;
}
// The provider's way to refuse a move still in flight for a rider whose placement is over.
void abandon(uint64_t ticket) {
    if (ticket && flight.ticket == ticket) flight.abandoned = true;
}
}  // namespace landing
}  // namespace kw

using kw::landing::Verdict;
using kw::recover::Destination;
using kw::recover::Place;

static const KilnAttachmentKey rider{1, 3, 11, 12};

static void reset() {
    kw::rider_recovery_provider_stop();
    flight = {};
    moves = 0;
    slab.clear();
    check_answer = Verdict::Clear;
    voxel_support = true;
    refusal = "";
    refuse_next = false;
    verify_answer = Verdict::Clear;
    verify_why = "NotGrounded";
}

int main() {
    kw::rider_recovery_provider_ready();
    assert(provider && provider->place && provider->settled && provider->placement_refused &&
           provider->standing_here && provider->forget);

    // An escape onto a prop needs its slab contact on the step after the complete check. When the slab answer comes
    // later (the one-per-step placement volume was spent elsewhere), that check is too old for the move: the search
    // checks the candidate again instead of resubmitting a stale proof until the deadline.
    {
        reset();
        voxel_support = false;
        slab = {Verdict::Pending};
        Place p = Place::Pending;
        int tries = 0;
        for (; tries < 8 && p == Place::Pending; ++tries) {
            p = provider->place(&rider, Destination::Escape, 0, 9);
            advance();
        }
        std::fprintf(stderr, "escape with a late slab answer: %s after %d steps\n",
                    p == Place::Accepted ? "Accepted" : p == Place::Refused ? "Refused" : "Pending", tries);
        assert(p == Place::Accepted);
    }

    // The core stops placing a rider (Stranded) with forget(): a move already submitted for it is abandoned, so its
    // final revalidation refuses and the rider is never displaced after the deadline. standing_here() then judges the
    // rider where it is.
    {
        reset();
        assert(provider->place(&rider, Destination::Nearby, 0, 9) == Place::Accepted);
        assert(flight.ticket);
        provider->forget(&rider);
        for (int i = 0; i < 4; ++i) advance();
        std::fprintf(stderr, "move in flight at forget: %u displacement(s)\n", moves);
        assert(moves == 0 && !flight.ticket);
        bool standing = false;
        for (int i = 0; i < 8 && !standing; ++i) {
            standing = provider->standing_here(&rider);
            advance();
        }
        assert(standing && moves == 0);
    }

    // The same after a transient final-revalidation refusal: the provider waits to resubmit the same destination
    // while its check has no budget. forget() drops that resubmission.
    {
        reset();
        assert(provider->place(&rider, Destination::Nearby, 0, 9) == Place::Accepted);
        refuse_next = true;
        refusal = "OriginScanLimit";
        advance();
        advance();
        assert(!flight.ticket && moves == 0);
        check_answer = Verdict::Pending;  // the scan limit holds: the resubmission waits
        for (int i = 0; i < 3; ++i) {
            assert(!provider->settled(&rider) && !provider->placement_refused(&rider));
            advance();
        }
        provider->forget(&rider);
        check_answer = Verdict::Clear;
        bool standing = false;
        for (int i = 0; i < 8 && !standing; ++i) {
            standing = provider->standing_here(&rider);
            assert(!provider->settled(&rider));
            advance();
        }
        assert(standing && moves == 0 && !flight.ticket);
    }
    // A native verification the query budget holds back (the per-step budgets, the operator's strict Gate frame-read
    // budget answering FrameBudget, the scanner's entity limit: all read as a budget wait) neither fails the move nor
    // spends a rung, however long it lasts; the core's settle grace bounds it. The move settles once the budget returns.
    for (const char* why : {"OriginBudget", "VolumeBudget", "OriginScanLimit"}) {
        reset();
        assert(provider->place(&rider, Destination::Nearby, 0, 9) == Place::Accepted);
        advance();
        advance();
        assert(moves == 1 && !flight.ticket);
        verify_answer = Verdict::Pending;
        verify_why = why;
        int refused_at = 0;
        for (int i = 1; i <= 200 && !refused_at; ++i) {
            assert(!provider->settled(&rider));
            if (provider->placement_refused(&rider)) refused_at = i;
            advance();
        }
        if (refused_at) std::fprintf(stderr, "verification held by %s: move failed after %d steps\n", why, refused_at);
        assert(!refused_at);
        verify_answer = Verdict::Clear;
        bool standing = false;
        for (int i = 0; i < 8 && !standing; ++i) {
            standing = provider->settled(&rider);
            assert(!provider->placement_refused(&rider));
            advance();
        }
        assert(standing && moves == 1);
    }
    // A body that does not settle for any other reason still fails the move after the settle window.
    {
        reset();
        assert(provider->place(&rider, Destination::Nearby, 0, 9) == Place::Accepted);
        advance();
        advance();
        verify_answer = Verdict::Pending;
        bool refused = false;
        for (int i = 0; i < 200 && !refused; ++i) {
            assert(!provider->settled(&rider));
            refused = provider->placement_refused(&rider);
            advance();
        }
        assert(refused);
    }
    std::puts("PASS rider recovery provider: late slab answers recheck; forget abandons a move in flight");
}
