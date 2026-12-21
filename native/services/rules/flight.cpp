// SPDX-License-Identifier: MIT
// gate: binder playerState (rules.flight: character flight)
// kiln.rules' character flight (feature rules.flight; docs/re/creative-mode-146.md Part 4; docs/kiln/services/rules.md):
// the character itself flies, in the game's BuildingFlying locomotion state (11), the building spark's. Three hooks, in
// the server world and in the player's prediction (the same rules and the same replicated input on both sides):
//
//  - the state: a mid hook right after locomotion_state's LocoNextState call (al = the game's next state, rsi the
//    ProgramContext, the Actor and DynamicLocomotion in the frame) applies flight_math::next_state: take off when
//    airborne, keep flying, land when grounded while sinking, fall when the rule or the conditions end.
//  - gravity: a mid hook in gravity_apply_velocity_actor after the step's time is read (xmm6 = the strength; a site of
//    its own, the glider's is earlier) zeroes it for an actor that may fly.
//  - the vertical input: an inline hook on the BuildingFlying mover sets DynamicLocomotion.inputVelocity.y from the
//    held Jump (climb) and Sneak (sink) bits of PlayerInput, faster with Sprint (the rule's flight_vertical_speed and
//    flight_vertical_sprint, 8 m/s and x2.5 by default), before the mover steers toward it. For
//    the length of that call the mover sees the body's default spring-acceleration row in all four of its rows: the
//    game picks the row from the actor's InSneakMode and Strafing flags, and the crouched and strafing rows say "do not
//    steer" at speed and when braking, so in the game's own sneak mode (the sneak key toggles it) the flight ignored
//    the sneak key and drifted on (GitHub issue #25; flight_math.h pin_rows).
//
// With KILN_RULES_FLIGHT_KEY (since 0.2.0-dev.32.37) CHARACTER_FLIGHT arms only while KILN_RULES_FLIGHT_ON is set too: the
// player's flight key, which their game sends to the server (Kiln.Rules) and the server puts in the same rules on both
// sides. The flight key's up and down are the game's own Jump and Sneak, pressed in the player's game (kiln.client.game_input),
// so they reach the server in the replicated PlayerInput like a held key.
//
// KILN_RULES_NOCLIP flies with the same three hooks (flight_math.h says where it differs); noclip.cpp adds the
// collision step and asks noclip_flight() here whose it may skip.
//
// Only entities with KILN_RULES_CHARACTER_FLIGHT or KILN_RULES_NOCLIP, or still in a flight owned by Kiln (their rules
// just ended), are touched: the building spark keeps its own state. Every body runs under a structured-exception guard; a fault counts,
// and the game's own decision stands.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>

#include "creative.h"
#include "flight_math.h"
#include "game_bits.h"
#include "game_functions/combat.g.h"
#include "game_functions/rules.g.h"
#include "game_functions/world.g.h"
#include "services/kiln_client.h"

namespace kiln_rules_flight {
namespace {

namespace gf = kiln::gate::functions;
using StateTap = gf::rules::locomotionState::tap_locoStateWrite;
using FlightGravTap = gf::rules::gravityApplyVelocityActor::tap_flightGravity;
namespace MoverFn = gf::rules::flightMover;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnClientApi* g_client = nullptr;

void logf(int level, const char* fmt, ...) {
    char b[512];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    if (n > 0) kiln_rules_bridge::log(level, b);
}

bool cst(const char* name, int64_t* out) { return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK; }
bool feat(const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); }

struct Subs {
    gf::Subscription state;
    gf::Subscription grav;
    gf::Subscription mover_before;
    gf::Subscription mover_after;
};
Subs& g_subs = *new Subs();

struct Layout {
    int64_t loco_actor = 0;    // locomotion_state: the Actor slot, rsp + (int8)
    int64_t loco_dynloco = 0;  // locomotion_state: the DynamicLocomotion slot, rbp + (int8)
    int64_t loco_state = 0;    // DynamicLocomotion.state
    int64_t grav_actor = 0;    // gravity_apply_velocity_actor: the Actor slot, rbp + (int8)
    int64_t mover_dynloco = 0;  // locomotion_execution's iterator: DynamicLocomotion
    int64_t mover_actor = 0;    // the iterator's Actor
    int64_t player_input = 0;   // the iterator's PlayerInput
    int64_t input_mask = 0;     // PlayerInput's digital input (the held bits follow at +8)
    int64_t mover_locomotion = 0;  // the iterator's Locomotion (the mover's spring-acceleration rows)
    int64_t spring_rows = 0;       // the rows' offset in Locomotion (velocityDefault)
} L;

// keen::actor::StateFlag bits (unchanged in 27054986)
constexpr uint8_t kGrounded = 0, kDead = 7, kClimbing = 34, kAttached = 36, kHangGliding = 37, kFloating = 43,
                  kUnderWater = 44;
// PlayerInputType Jump, Sprint and Sneak: this build's numbers (game_bits.h, kiln_rules_bits::g_input)
constexpr uint32_t kFlies = KILN_RULES_CHARACTER_FLIGHT | KILN_RULES_NOCLIP;  // the rule flags that fly the character

struct Stats {
    std::atomic<uint64_t> takeoffs{0}, landings{0}, ends{0}, faults{0};
} S;

// Ownership is keyed by the locomotion object as well as the entity. It does not expire with wall time: a paused
// prediction can resume after its rule was revoked. Player ids have two ownership slots (server and prediction).
// The bounded extra history serves simulated characters (at most 16 extra rule ids, on two worlds).
//
// The object moves. The game keeps an entity's components by archetype, so adding a component or taking one away
// copies all of them to another place: every teleport adds the Teleport component and takes it away the step after
// (docs/re/creatures.md 1.4), and other components come and go too. The record keeps its bytes, BuildingFlying included,
// but no longer its address. So a BuildingFlying record of an entity whose Kiln flight has not been seen to end, at an
// address that is not one of its own, is that flight's record moved: it takes the place of the entity's record seen
// least recently (a host's other world sees its own record every step; a paused one takes its place back when it
// resumes). Without this, a teleport left the character in the sticky BuildingFlying state with no hook to end it: no
// walking and no animation, with collision back. An entity whose Kiln flight is over has nothing that could have moved
// (the end of a flight, where the game puts the flying state back afterwards, is take_back's below).
constexpr int kRecent = 64;
std::atomic<bool> g_flew{false};
std::atomic<uintptr_t> g_player_dyn[1024][2]{};
std::atomic<uint64_t> g_player_seen[1024][2]{};  // g_seen when the slot's record was last seen by the state hook
std::atomic<uint32_t> g_recent_id[kRecent]{};
std::atomic<uintptr_t> g_recent_dyn[kRecent]{};
std::atomic<uint64_t> g_recent_seen[kRecent]{};
std::atomic<unsigned> g_next_recent{0};
std::atomic<uint64_t> g_seen{0};
std::atomic<uint32_t> g_local_player{0};  // refreshed once per client tick, never a service call per actor
// the moves followed, and the last one, for the log (refresh() reports them once a tick)
std::atomic<uint64_t> g_moves{0};
std::atomic<uint32_t> g_move_entity{0};
std::atomic<uintptr_t> g_move_from{0}, g_move_to{0};

std::atomic<uint64_t> g_pinned{0};    // mover calls that ran with the body's default row pinned (hk_mover)
std::atomic<bool> g_pinned_told{false};

// The end of Kiln's flight of a character (since 0.2.0-dev.33.23; flight_math.h end_owed): the records Kiln may still take
// since the character's last take-off, and the tick until which the end of its flight is Kiln's. Player ids by index,
// other ids (simulated characters) in a small table that reuses its oldest entry.
struct Owed {
    std::atomic<uint32_t> id{0}, takes{0};
    std::atomic<uint64_t> until{0};
};
Owed g_owed_player[1024];
constexpr int kOwedExtra = 32;
Owed g_owed_extra[kOwedExtra];
std::atomic<unsigned> g_owed_next{0};
std::atomic<uint64_t> g_ticks{0};  // refresh(): the server's and the client's ticks
// the records taken back, and the last one, for the log (refresh() reports them once a tick): its thread (a host's server
// world and its prediction step on threads of their own) and how many ticks after the end of the flight it came
std::atomic<uint64_t> g_taken{0};
std::atomic<uint32_t> g_taken_entity{0};
std::atomic<uintptr_t> g_taken_dyn{0};
std::atomic<uint32_t> g_taken_thread{0};
std::atomic<uint64_t> g_taken_after{0};
// The first end of a world that Kiln no longer takes back, for the log (refresh() reports it once): kLate, a flying
// state of a character Kiln flew that turned up more than kEndTicks after the end; kSpent, the last of the kEndTakes
// records of a take-off taken back (a later one is left alone). Either way a flight that stays on after that is not
// Kiln's to end, and the line says why.
constexpr uint32_t kLate = 1, kSpent = 2;
std::atomic<bool> g_left_claimed{false}, g_left_told{false};
std::atomic<uint32_t> g_left_why{0}, g_left_entity{0}, g_left_thread{0};
std::atomic<uint64_t> g_left_after{0};

uint64_t stamp() { return g_seen.fetch_add(1, std::memory_order_relaxed) + 1; }

void note_flying(uint32_t e, const void* dyn) {
    g_flew.store(true, std::memory_order_relaxed);
    const auto ptr = reinterpret_cast<uintptr_t>(dyn);
    if (e && e <= 1023) {
        auto& slots = g_player_dyn[e];
        auto& seen = g_player_seen[e];
        int at = slots[0].load() == ptr ? 0 : slots[1].load() == ptr ? 1 : -1;
        for (int i = 0; at < 0 && i < 2; ++i) {
            uintptr_t empty = 0;
            if (slots[i].compare_exchange_strong(empty, ptr)) at = i;
        }
        if (at < 0) {
            at = seen[0].load() <= seen[1].load() ? 0 : 1;  // both taken: the one seen least recently
            slots[at].store(ptr);
        }
        seen[at].store(stamp(), std::memory_order_relaxed);
        return;
    }
    for (int i = 0; i < kRecent; ++i)
        if (g_recent_id[i].load() == e && g_recent_dyn[i].load() == ptr) {
            g_recent_seen[i].store(stamp(), std::memory_order_relaxed);
            return;
        }
    const unsigned i = g_next_recent.fetch_add(1) % kRecent;
    g_recent_dyn[i].store(ptr);
    g_recent_id[i].store(e);
    g_recent_seen[i].store(stamp(), std::memory_order_relaxed);
}

// `dyn` is the record of a flight of `e` that Kiln has not seen end, moved there (see above): it replaces the entity's
// record seen least recently. False when Kiln has no such flight of `e`.
bool follow_move(uint32_t e, const void* dyn) {
    if (!e) return false;
    const auto ptr = reinterpret_cast<uintptr_t>(dyn);
    uintptr_t from = 0;
    if (e <= 1023) {
        auto& slots = g_player_dyn[e];
        auto& seen = g_player_seen[e];
        int pick = -1;
        for (int i = 0; i < 2; ++i)
            if (slots[i].load() != 0 && (pick < 0 || seen[i].load() < seen[pick].load())) pick = i;
        if (pick < 0) return false;
        from = slots[pick].exchange(ptr);
        seen[pick].store(stamp(), std::memory_order_relaxed);
    } else {
        int pick = -1;
        for (int i = 0; i < kRecent; ++i)
            if (g_recent_id[i].load() == e && g_recent_dyn[i].load() != 0 &&
                (pick < 0 || g_recent_seen[i].load() < g_recent_seen[pick].load()))
                pick = i;
        if (pick < 0) return false;
        from = g_recent_dyn[pick].exchange(ptr);
        g_recent_seen[pick].store(stamp(), std::memory_order_relaxed);
    }
    g_move_entity.store(e, std::memory_order_relaxed);
    g_move_from.store(from, std::memory_order_relaxed);
    g_move_to.store(ptr, std::memory_order_relaxed);
    g_moves.fetch_add(1, std::memory_order_relaxed);
    return true;
}

bool flown_recently(uint32_t e, const void* dyn) {
    if (e && e <= 1023) return g_player_dyn[e][0].load() == reinterpret_cast<uintptr_t>(dyn) ||
                              g_player_dyn[e][1].load() == reinterpret_cast<uintptr_t>(dyn);
    for (int i = 0; i < kRecent; ++i)
        if (g_recent_id[i].load() == e && g_recent_dyn[i].load() == reinterpret_cast<uintptr_t>(dyn)) return true;
    return false;
}

// True when `dyn` was a record of `e` Kiln knew.
bool forget_flying(uint32_t e, const void* dyn) {
    auto ptr = reinterpret_cast<uintptr_t>(dyn);
    bool gone = false;
    if (e && e <= 1023) {
        gone = g_player_dyn[e][0].compare_exchange_strong(ptr, 0);
        ptr = reinterpret_cast<uintptr_t>(dyn);
        gone = g_player_dyn[e][1].compare_exchange_strong(ptr, 0) || gone;
    } else {
        for (int i = 0; i < kRecent; ++i)
            if (g_recent_id[i].load() == e) {
                ptr = reinterpret_cast<uintptr_t>(dyn);
                gone = g_recent_dyn[i].compare_exchange_strong(ptr, 0) || gone;
            }
    }
    return gone;
}

Owed* owed(uint32_t e, bool make) {
    if (!e) return nullptr;
    if (e <= 1023) return &g_owed_player[e];
    for (auto& o : g_owed_extra)
        if (o.id.load() == e) return &o;
    if (!make) return nullptr;
    Owed& o = g_owed_extra[g_owed_next.fetch_add(1) % kOwedExtra];
    o.takes.store(0);
    o.until.store(0);
    o.id.store(e);
    return &o;
}

// Kiln took `e` off: the records it may take back start over.
void took_off(uint32_t e) {
    if (Owed* o = owed(e, true)) o->takes.store(flight_math::kEndTakes, std::memory_order_relaxed);
}

// A flight of `e` that Kiln knew ended (Kiln ended or landed it, or saw its record out of BuildingFlying).
void flight_ended(uint32_t e) {
    if (Owed* o = owed(e, false))
        o->until.store(flight_math::end_until(g_ticks.load(std::memory_order_relaxed)), std::memory_order_relaxed);
}

// Another party took `e` off: no flight of it is Kiln's to take back.
void disown(uint32_t e) {
    if (Owed* o = owed(e, false)) o->takes.store(0, std::memory_order_relaxed);
}

// The first end a world leaves alone, for the log (report_left).
void left_alone(uint32_t why, uint32_t e, uint64_t after) {
    if (g_left_claimed.load(std::memory_order_relaxed) || g_left_claimed.exchange(true)) return;
    g_left_entity.store(e, std::memory_order_relaxed);
    g_left_after.store(after, std::memory_order_relaxed);
    g_left_thread.store(GetCurrentThreadId(), std::memory_order_relaxed);
    g_left_why.store(why, std::memory_order_release);
}

// `dyn`, a record of `e` in BuildingFlying that Kiln has no record of, is Kiln's flight when the end of Kiln's flight of
// `e` is still Kiln's (flight_math.h end_owed): the game put the state back after Kiln ended it, or it is another copy
// of the character whose record Kiln lost (a hosting game has two).
bool take_back(uint32_t e, const void* dyn) {
    Owed* o = owed(e, false);
    if (!o) return false;
    const uint64_t now = g_ticks.load(std::memory_order_relaxed);
    const uint64_t until = o->until.load(std::memory_order_relaxed);
    const uint64_t after = now + flight_math::kEndTicks - until;  // ticks since the end (until != 0)
    uint32_t takes = o->takes.load(std::memory_order_relaxed);
    do {
        if (!flight_math::end_owed(takes, until, now)) {
            // takes left but the window is over: a flight of a character Kiln flew, later than Kiln takes one back
            if (takes && until && now > until) left_alone(kLate, e, after);
            return false;
        }
    } while (!o->takes.compare_exchange_weak(takes, takes - 1, std::memory_order_relaxed));
    if (takes == 1) left_alone(kSpent, e, after);
    note_flying(e, dyn);
    g_taken_entity.store(e, std::memory_order_relaxed);
    g_taken_dyn.store(reinterpret_cast<uintptr_t>(dyn), std::memory_order_relaxed);
    g_taken_thread.store(GetCurrentThreadId(), std::memory_order_relaxed);
    g_taken_after.store(after, std::memory_order_relaxed);
    g_taken.fetch_add(1, std::memory_order_relaxed);
    return true;
}

// Kiln's flight of `e` is in `dyn`: a record Kiln took off with, or (`flying`: `dyn` is in BuildingFlying) the record of
// a flight of `e` that has not ended, moved there, or one whose end Kiln has not seen hold yet (take_back).
bool owned(uint32_t e, const void* dyn, bool flying) {
    return flown_recently(e, dyn) || (flying && (follow_move(e, dyn) || take_back(e, dyn)));
}

// The log hears of moves once a tick, the first few of a world only (a flight through many teleports is quiet).
constexpr uint64_t kMovesTold = 8;
std::atomic<uint64_t> g_moves_told{0};
void report_moves() {
    const uint64_t n = g_moves.load(std::memory_order_relaxed);
    uint64_t told = g_moves_told.load(std::memory_order_relaxed);
    if (n == told || told >= kMovesTold || !g_moves_told.compare_exchange_strong(told, n)) return;
    logf(KILN_LOG_INFO, "character flight: entity %u's locomotion record moved (0x%llx -> 0x%llx: the game moved its components, as a "
         "teleport does); still in Kiln's flight (%llu move(s) followed%s)", g_move_entity.load(), (unsigned long long)g_move_from.load(),
         (unsigned long long)g_move_to.load(), (unsigned long long)n, n >= kMovesTold ? "; further ones without a line" : "");
}

std::atomic<uint64_t> g_taken_told{0};
void report_taken() {
    const uint64_t n = g_taken.load(std::memory_order_relaxed);
    uint64_t told = g_taken_told.load(std::memory_order_relaxed);
    if (n == told || told >= kMovesTold || !g_taken_told.compare_exchange_strong(told, n)) return;
    logf(KILN_LOG_INFO, "character flight: entity %u is in the flying state at a locomotion record Kiln had no record of (0x%llx, "
         "thread %u) %llu tick(s) after its flight ended: still Kiln's flight (the game put the state back, or another copy of "
         "the character), so it ends or flies on by the character's rules (%llu taken%s)", g_taken_entity.load(),
         (unsigned long long)g_taken_dyn.load(), g_taken_thread.load(), (unsigned long long)g_taken_after.load(),
         (unsigned long long)n, n >= kMovesTold ? "; further ones without a line" : "");
}

void report_left() {
    const uint32_t why = g_left_why.load(std::memory_order_acquire);
    if (!why || g_left_told.load(std::memory_order_relaxed) || g_left_told.exchange(true)) return;
    if (why == kLate)
        logf(KILN_LOG_INFO, "character flight: entity %u is in the flying state at a locomotion record Kiln has no record of "
             "(thread %u) %llu ticks after its flight ended, later than Kiln takes a flight back (%llu ticks): left alone "
             "(another mod's flight, or the flying state put back late; the first of this world)", g_left_entity.load(),
             g_left_thread.load(), (unsigned long long)g_left_after.load(), (unsigned long long)flight_math::kEndTicks);
    else
        logf(KILN_LOG_INFO, "character flight: entity %u came back in the flying state %u times after its flight ended (thread %u, "
             "%llu ticks after the end), as many as Kiln takes back per take-off: further ones are left alone (another mod "
             "keeps the state there; the first of this world)", g_left_entity.load(), (unsigned)flight_math::kEndTakes,
             g_left_thread.load(), (unsigned long long)g_left_after.load());
}

bool flight_possible() {
    return (kiln_rules_bridge::flags_seen() & kFlies) != 0 ||
           g_flew.load(std::memory_order_relaxed);
}

// The rules of the entity a program runs for: the server world's per-entity rules, else (a joined client's prediction)
// the local player's for the local player. The locomotion programs' contexts do not tell the worlds apart; they need
// not: per-entity rules exist only where a server world runs (a dedicated server, a hosting game, where the host's
// prediction sees the same values).
bool rules_for(void* ctx, uint32_t* entity, KilnRulesPlayer* out, bool* faulted = nullptr) {
    *entity = 0;
    if (!ctx) return false;
    const auto res = gf::world::currentEntityId::call(g_owner, ctx, entity);
    if (!res.ok()) {
        if (res.status == KILN_GF_ERR_FAULTED) {
            if (faulted) *faulted = true;
            else S.faults.fetch_add(1, std::memory_order_relaxed);
        }
        return false;
    }
    const uint32_t e = *entity;
    if (e == 0) return false;
    if (kiln_rules_bridge::may_have_rules(e) && kiln_rules_bridge::rules_of(e, out)) return true;
    return e == g_local_player.load(std::memory_order_relaxed) && kiln_rules_bridge::local_rules(out);
}

bool actor_flag(void* actor, uint8_t flag) {
    const auto res = gf::combat::actorStateTest::call(g_owner, actor, flag);
    if (res.status == KILN_GF_ERR_FAULTED) S.faults.fetch_add(1, std::memory_order_relaxed);
    return res.ok() && res.value;
}

flight_math::Actor actor_of(void* actor) {
    flight_math::Actor a;
    a.grounded = actor_flag(actor, kGrounded);
    a.dead = actor_flag(actor, kDead);
    a.gliding = actor_flag(actor, kHangGliding);
    a.water = actor_flag(actor, kFloating) || actor_flag(actor, kUnderWater);
    a.climbing = actor_flag(actor, kClimbing) || actor_flag(actor, kAttached);
    // Building-area eligibility is authored in the server snapshot, never inferred from the forced actor zone bit.
    return a;
}

// CHARACTER_FLIGHT, and with the flight key only while the player turned flight on (flight_math.h character_flight)
bool flight(const KilnRulesPlayer& r) {
    return flight_math::character_flight((r.flags & KILN_RULES_CHARACTER_FLIGHT) != 0, (r.flags & KILN_RULES_FLIGHT_KEY) != 0,
                                         (r.flags & KILN_RULES_FLIGHT_ON) != 0);
}
bool noclip(const KilnRulesPlayer& r) { return (r.flags & KILN_RULES_NOCLIP) != 0; }
bool base_only(const KilnRulesPlayer& r) { return (r.flags & KILN_RULES_FLIGHT_BASE_ONLY) != 0; }
// armed: the rules let the character fly, by CHARACTER_FLIGHT (with the flight key: turned on) or by NOCLIP (which flies
// everywhere: flight_math.h).
bool armed(const KilnRulesPlayer& r) { return flight(r) || noclip(r); }

// ---- the state, right after LocoNextState ----
void state_body(StateTap::ModifyEvent& ev) {
    if (!flight_possible()) return;
    auto* dyn = *reinterpret_cast<uint8_t**>(reinterpret_cast<uintptr_t>(ev.frameBase) + static_cast<int8_t>(L.loco_dynloco));
    void* actor = *reinterpret_cast<void**>(reinterpret_cast<uintptr_t>(ev.stackPtr) + static_cast<uint8_t>(L.loco_actor));
    if (!dyn || !actor) return;
    const uint8_t cur = dyn[L.loco_state];
    const uint8_t game = ev.nextState;
    // the game's decision itself enters BuildingFlying: a take-off another party decided (the game's own decision never
    // does for a character; another mod's flight hooks it), whose flight is not Kiln's to take back (take_back)
    const bool their_takeoff = cur != flight_math::kBuildingFlying && game == flight_math::kBuildingFlying;
    if (cur != flight_math::kBuildingFlying && !their_takeoff && !(kiln_rules_bridge::flags_seen() & kFlies)) return;
    uint32_t e = 0;
    KilnRulesPlayer r{};
    const bool has = rules_for(ev.programCtx, &e, &r);
    const bool was_ours = owned(e, dyn, cur == flight_math::kBuildingFlying);
    const bool enabled = has && armed(r);
    if (their_takeoff && !enabled) disown(e);
    if (!enabled && !(cur == flight_math::kBuildingFlying && was_ours)) return;
    float input_vy = 0.0f;
    std::memcpy(&input_vy, dyn + 4, sizeof input_vy);  // inputVelocity.y
    // A BuildingFlying state Kiln did not start (another mod's flight, a game feature) is not Kiln's to keep, to end
    // or to count as its own: only a take-off from here makes a flight Kiln's, wherever the game moves its record
    // afterwards (owned). NoClip's collision step asks exactly that (noclip_flight below).
    const bool ours = cur != flight_math::kBuildingFlying || was_ours;
    const uint8_t next = flight_math::next_state(cur, game, ours, enabled && flight(r), base_only(r), actor_of(actor), input_vy,
                                                 enabled && noclip(r));
    if (next == flight_math::kBuildingFlying && ours) {
        note_flying(e, dyn);
        if (cur != flight_math::kBuildingFlying) took_off(e);
    } else if (ours && forget_flying(e, dyn)) {
        flight_ended(e);
    }
    if (next == game) return;
    if (next == flight_math::kBuildingFlying) S.takeoffs.fetch_add(1, std::memory_order_relaxed);
    else if (next == flight_math::kWalking) S.landings.fetch_add(1, std::memory_order_relaxed);
    else S.ends.fetch_add(1, std::memory_order_relaxed);
    ev.nextState = next;
}

// ---- gravity, after the strength is chosen and the step's time read ----
void grav_body(FlightGravTap::ModifyEvent& ev) {
    if (ev.gravity == 0.0f || !(kiln_rules_bridge::flags_seen() & kFlies)) return;
    uint32_t e = 0;
    KilnRulesPlayer r{};
    if (!rules_for(ev.programCtx, &e, &r) || !armed(r)) return;
    void* actor = *reinterpret_cast<void**>(reinterpret_cast<uintptr_t>(ev.frameBase) + static_cast<int8_t>(L.grav_actor));
    if (!actor) return;
    const auto a = actor_of(actor);
    if (!flight_math::allowed_noclip(noclip(r), a) && !flight_math::allowed(flight(r), base_only(r), a)) return;
    ev.gravity = 0.0f;
}

// ---- the vertical input, before the BuildingFlying mover ----
// True when Kiln steers this character's flight: the mover then runs with the default row pinned (hk_mover_before/after).
bool mover_pre(uint8_t* it) {
    if (!(kiln_rules_bridge::flags_seen() & kFlies)) return false;
    void* ctx = *reinterpret_cast<void**>(it);
    auto* dyn = *reinterpret_cast<float* const*>(it + L.mover_dynloco);
    const auto* input = *reinterpret_cast<const uint8_t* const*>(it + L.player_input);
    if (!ctx || !dyn || !input) return false;  // players only (the spark has no PlayerInput)
    uint32_t e = 0;
    KilnRulesPlayer r{};
    if (!rules_for(ctx, &e, &r) || !armed(r)) return false;
    // PlayerInput's held bits are the keys as held (the client's digital input, before the game's own toggle logic for
    // sneak and walk; docs/re/rules.md 8.1): sneak sinks while it is held, whatever the sneak toggle setting.
    const uint64_t held = *reinterpret_cast<const uint64_t*>(input + L.input_mask + 8);
    const kiln_rules_bits::Input& ib = kiln_rules_bits::g_input;
    // the speeds are the rule's (store() in rules.cpp holds them to flight_math::vertical; since 0.2.0-dev.33.23)
    dyn[1] = flight_math::climb(kiln_rules_bits::held(held, ib.jump), kiln_rules_bits::held(held, ib.sneak),
                                kiln_rules_bits::held(held, ib.sprint), r.flight_vertical_speed, r.flight_vertical_sprint);
    return true;
}

void hk_state(StateTap::ModifyEvent& ev) {
    __try {
        state_body(ev);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
}

void hk_grav(FlightGravTap::ModifyEvent& ev) {
    __try {
        grav_body(ev);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
}

bool mover_guarded(uint8_t* it) {
    __try {
        return mover_pre(it);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
    return false;
}

// The rows the mover is to see: false leaves the game's own (an unreadable Locomotion counts as a fault).
bool pin_guarded(uint8_t* it, uint8_t* rows, uint8_t** real) {
    __try {
        *real = *reinterpret_cast<uint8_t**>(it + L.mover_locomotion);
        return flight_math::pin_rows(*real, L.spring_rows, rows);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
    return false;
}

struct MoverFrame {
    alignas(16) uint8_t rows[flight_math::kPinnedBytes];
    void* iterator = nullptr;
    uint8_t** slot = nullptr;
    uint8_t* real = nullptr;
};
constexpr int kMoverDepth = 8;
thread_local MoverFrame t_mover_stack[kMoverDepth];
thread_local int t_mover_depth = 0;

void hk_mover_before(MoverFn::BeforeEvent& ev) {
    if (t_mover_depth >= kMoverDepth) return;
    auto* it = static_cast<uint8_t*>(ev.iterator);
    MoverFrame& f = t_mover_stack[t_mover_depth];
    f.iterator = nullptr;
    f.slot = nullptr;
    f.real = nullptr;
    if (!it || !mover_guarded(it) || !pin_guarded(it, f.rows, &f.real)) return;
    // The iterator is locomotion_execution's own (on its stack, one per thread): the slot is put back in after,
    // and the mover reads it once, for the row only (rules_sigdb_test.py checks both exes).
    f.iterator = ev.iterator;
    f.slot = reinterpret_cast<uint8_t**>(it + L.mover_locomotion);
    *f.slot = f.rows;
    ++t_mover_depth;
    g_pinned.fetch_add(1, std::memory_order_relaxed);
}

void hk_mover_after(MoverFn::AfterEvent& ev) {
    if (t_mover_depth <= 0) return;
    MoverFrame& f = t_mover_stack[t_mover_depth - 1];
    if (f.iterator != ev.iterator) return;
    --t_mover_depth;
    if (f.slot) {
        *f.slot = f.real;
        f.slot = nullptr;
        f.real = nullptr;
    }
    f.iterator = nullptr;
}

}  // namespace

// noclip.cpp: is `dyn` (an entity's DynamicLocomotion) in a flight Kiln started, and do `ctx`'s rules carry NoClip now.
bool noclip_flight(void* ctx, const uint8_t* dyn, uint32_t* entity, bool* faulted) {
    if (!(kiln_rules_bridge::flags_seen() & KILN_RULES_NOCLIP)) return false;
    if (dyn[L.loco_state] != flight_math::kBuildingFlying) return false;
    KilnRulesPlayer r{};
    return rules_for(ctx, entity, &r, faulted) && noclip(r) && owned(*entity, dyn, true);
}

// flight_pose.cpp: is `dyn` (an entity's DynamicLocomotion) in a flight Kiln started. Read-only: an ownership the state
// hook has not followed yet (a moved record, a flight not taken off yet) answers false, and the game's own answer stands
// for that step. `rules` gets the entity's rules (zero when it has none now: its flight is ending).
bool kiln_flight(void* ctx, const uint8_t* dyn, KilnRulesPlayer* rules, bool* faulted) {
    if (!g_api || !dyn || !flight_possible()) return false;
    if (dyn[L.loco_state] != flight_math::kBuildingFlying) return false;
    uint32_t e = 0;
    KilnRulesPlayer r{};
    const bool has = rules_for(ctx, &e, &r, faulted);
    if (!e || !flown_recently(e, dyn)) return false;
    if (rules) *rules = has ? r : KilnRulesPlayer{};
    return true;
}

void forget_local() { g_local_player.store(0); }

// A server world started here and no prediction world has since: a host's session is beginning.
static std::atomic<bool> g_server_began{false};

// Flight ownership is keyed by a character's objects, and the locomotion hooks cannot tell which world a character is
// in. So the table is one for all worlds, and the world events decide when it is forgotten:
// - A world with characters in it (server, prediction) stops: everything goes; its objects die with it, and on a host
//   the worlds of a session stop together. The client's own world (camera, presentation) has no locomotion: when
//   only that one stops, nothing is forgotten.
// - A world starts: it has no flights yet, and another world may be running with characters in Kiln's flight (a host's
//   server world when its prediction starts). Forgetting ownership then orphaned those flights: still flying, and no
//   longer Kiln's to land or to end. So a start forgets nothing, with one exception: where the core does not see
//   world stops (`stops_seen` false: KilnSessionInfo.lifecycle) and this is not the first world of its kind
//   (`session` > 1), it may replace one whose stop nobody saw, and ownership from that one must not meet a new
//   character at an old address.
//   A host's worlds start in one order: the server's, then the prediction. That prediction start belongs to the
//   session the server start began (and already forgot everything for): it forgets nothing, or a character that got
//   NoClip in the new server world in between were left flying inside something with collision back on.
// The cached local identity is dropped at every event.
void world(uint32_t event, uint32_t kind, uint32_t session, bool stops_seen) {
    const bool has_characters = kind != KILN_WORLD_CLIENT;
    bool forget = false;
    if (event == KILN_WORLD_STOPPING && has_characters) {
        forget = true;
        if (kind == KILN_WORLD_SERVER) g_server_began.store(false);
    } else if (event == KILN_WORLD_STARTED && has_characters) {
        const bool same_session = kind == KILN_WORLD_PREDICTION && g_server_began.exchange(false);
        if (kind == KILN_WORLD_SERVER) g_server_began.store(true);
        forget = !stops_seen && session > 1 && !same_session;
    }
    if (forget) reset();
    else forget_local();
}

void reset() {
    g_local_player.store(0);
    g_flew.store(false);
    for (auto& slots : g_player_dyn) for (auto& ptr : slots) ptr.store(0);
    for (auto& seen : g_player_seen) for (auto& at : seen) at.store(0);
    for (int i = 0; i < kRecent; ++i) { g_recent_id[i].store(0); g_recent_dyn[i].store(0); g_recent_seen[i].store(0); }
    g_moves.store(0);
    g_moves_told.store(0);
    for (auto& o : g_owed_player) { o.takes.store(0); o.until.store(0); }
    for (auto& o : g_owed_extra) { o.id.store(0); o.takes.store(0); o.until.store(0); }
    g_taken.store(0);
    g_taken_told.store(0);
    g_left_why.store(0);
    g_left_claimed.store(false);
    g_left_told.store(false);
}

void refresh() {
    g_ticks.fetch_add(1, std::memory_order_relaxed);
    if (!g_api) return;
    report_moves();
    report_taken();
    report_left();
    if (g_pinned.load(std::memory_order_relaxed) && !g_pinned_told.exchange(true))
        logf(KILN_LOG_INFO, "character flight: the mover steers with the body's default row (the game's sneak and strafing rows "
             "are not used while Kiln flies a character)");
    KilnClientState st{};
    st.size = sizeof st;
    // Hosts use the authoritative per-entity snapshots in both worlds. A stale local snapshot must never regrant
    // flight to the server after that player's rule has been cleared.
    const uint32_t p = g_client && g_client->state && g_client->state(&st) == KILN_OK && st.session == KILN_SESSION_REMOTE
        ? st.local_player : 0;
    g_local_player.store(p, std::memory_order_relaxed);
}

void KILN_CALL client_pre(const KilnTickInfo*, void*) {
    refresh();
    // A joined game has no server tick: NoClip's "active" ages with the client's (a host's ages with its server's).
    if (g_local_player.load(std::memory_order_relaxed) != 0) kiln_rules_noclip::tick();
}

uint32_t install(const KilnApi* api, KilnOwner owner, std::string& off) {
    g_api = api;
    g_owner = owner;
    if (!gf::bound() && api) gf::bind_from(api);
    g_subs.state.reset();
    g_subs.grav.reset();
    g_subs.mover_before.reset();
    g_subs.mover_after.reset();
    g_client = static_cast<const KilnClientApi*>(
        api->service(KilnStr{KILN_CLIENT_SERVICE, sizeof(KILN_CLIENT_SERVICE) - 1}, KILN_CLIENT_VERSION));
    if (g_client && g_client->subscribe_tick) {
        KilnHandle handle = 0;
        g_client->subscribe_tick(0, KILN_TICK_PRE, &client_pre, nullptr, &handle);
    }
    const uintptr_t state_site = StateTap::address();
    const uintptr_t grav_site = FlightGravTap::address();
    const uintptr_t mover = MoverFn::address();
    if (!(feat("rules.flight") && gf::world::currentEntityId::is_resolved() && gf::combat::actorStateTest::is_resolved() &&
          state_site && grav_site && mover && cst("rules/loco.actor", &L.loco_actor) &&
          cst("rules/loco.dynloco", &L.loco_dynloco) && cst("rules/loco.state", &L.loco_state) &&
          cst("rules/flight.grav_actor", &L.grav_actor) && cst("rules/flight.dynloco", &L.mover_dynloco) &&
          cst("rules/flight.actor", &L.mover_actor) && cst("rules/loco.player_input", &L.player_input) &&
          cst("rules/input.mask", &L.input_mask) && cst("rules/flight.locomotion", &L.mover_locomotion) &&
          cst("rules/flight.spring_rows", &L.spring_rows))) {
        off += off.empty() ? "character flight (rules.flight)" : ", character flight (rules.flight)";
        return 0;
    }
    // Since 0.2.0-dev.32.37 also while Creative Mode runs: its flight and Kiln's are both there, and Kiln flies only a
    // player whose rules carry the flight (Kiln.Rules starts Kiln's flight off for them while Creative Mode runs).
    // The rows are pinned through a slot of the mover's iterator: anything but a small pointer slot and rows near the
    // start of Locomotion is not the layout this was written for, and flight stays off (a flight that cannot hold its
    // speed in the game's sneak mode is the bug of issue #25).
    if (L.mover_locomotion < 0 || L.mover_locomotion > 0x400 || L.mover_locomotion % 8 != 0 || L.mover_locomotion == L.mover_dynloco ||
        L.spring_rows < 0 || L.spring_rows > flight_math::kRowsMax) {
        logf(KILN_LOG_ERROR, "character flight: unexpected mover layout (Locomotion slot %lld, rows at %lld); it stays off",
             (long long)L.mover_locomotion, (long long)L.spring_rows);
        off += off.empty() ? "character flight (unexpected layout)" : ", character flight (unexpected layout)";
        return 0;
    }
    // all three or none: a state without its gravity or input would leave a player stuck in the air
    g_subs.state = StateTap::modify<&hk_state>(owner, 0, 0, "rules/LocoStateWrite");
    g_subs.grav = FlightGravTap::modify<&hk_grav>(owner, 0, 0, "rules/FlightGravity");
    g_subs.mover_after = MoverFn::after<&hk_mover_after>(owner, 0, 0, "rules/FlightMover");
    if (g_subs.mover_after) g_subs.mover_before = MoverFn::before<&hk_mover_before>(owner, 0, 0, "rules/FlightMover");
    if (!g_subs.state || !g_subs.grav || !g_subs.mover_before || !g_subs.mover_after) {
        logf(KILN_LOG_ERROR, "character flight: hooking failed (state %d, gravity %d, mover %d); it stays off",
             bool(g_subs.state), bool(g_subs.grav), bool(g_subs.mover_before && g_subs.mover_after));
        g_subs.state.reset();
        g_subs.grav.reset();
        g_subs.mover_before.reset();
        g_subs.mover_after.reset();
        off += off.empty() ? "character flight (hook failed)" : ", character flight (hook failed)";
        return 0;
    }
    refresh();
    const auto base = reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr));
    logf(KILN_LOG_INFO, "character flight: state rva 0x%llx, gravity 0x%llx, mover 0x%llx (BuildingFlying for players with the rule)",
         (unsigned long long)(state_site - base), (unsigned long long)(grav_site - base), (unsigned long long)(mover - base));
    return KILN_RULES_HOOK_FLIGHT | KILN_RULES_HOOK_FLIGHT_KEY;  // these hooks read FLIGHT_KEY and FLIGHT_ON (since 0.2.0-dev.32.37)
}

void counters(uint64_t* takeoffs, uint64_t* landings, uint64_t* ends, uint64_t* faults) {
    *takeoffs = S.takeoffs.load();
    *landings = S.landings.load();
    *ends = S.ends.load();
    *faults = S.faults.load();
}

}  // namespace kiln_rules_flight
