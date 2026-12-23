// SPDX-License-Identifier: MIT
// The game's side of flight_lead.h (flight_lead.cpp): what world.cpp calls, and the private table that Kiln.Gameplay hands the
// server's messages to and that kiln.camera asks. Client world only.
#pragma once
#include "flight_lead.h"
#include "kiln_api.h"
#include "services/kiln_world.h"

namespace kw::flight_lead {

constexpr char kService[] = "kiln.internal.flight_lead";

enum What : uint32_t {
    kOver = 0,  // the mod took it back, or the ride is over
    kHeld = 1,  // set, but it doesn't count now: on the ground, taking off, landing, after a hit
    kLeads = 2,
};

// Kiln.FlightLeadState
enum State : uint32_t {
    kNone = 0,
    kOn = 1,
    kWaits = 2,
    kNoInput = 3,
    kUnavailable = 4,
};

struct Reading {
    uint32_t size;
    uint32_t state;
    uint32_t rider, body;
    float bank, nose, turn;  // what it added in the last frame, degrees
    float delay;             // how long an answer takes, seconds
};
static_assert(sizeof(Reading) == 32);  // kiln-game-value: not a game value: Kiln's own kiln.internal.flight_lead table

struct Table {
    KilnServiceHeader header;
    // What the server says of this rider's mount. `round_trip`: seconds, negative when nobody knows. Counts for 5 seconds.
    KilnResult(KILN_CALL* tell)(uint32_t rider, uint32_t body, uint32_t what, const Hint* hint, float round_trip);
    KilnResult(KILN_CALL* read)(Reading* out);
    // `pose` as entity's RenderTransform has it now; 1: it was changed to the one without the lead. After the frame's programs.
    uint32_t(KILN_CALL* without)(uint32_t entity, Pose* pose);
};

void ready();                                   // boot, on_ready
bool pre();                                     // client Pre, main thread. True: new stages wait for the wraps' own Pre
void world_event(const KilnWorldEvent* event);
void shutdown();

extern double (*clock)();  // seconds; tests set it

}  // namespace kw::flight_lead
