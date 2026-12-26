// SPDX-License-Identifier: MIT
// gate: binder frame (the production rider recovery destinations: guarded stock moves and native standing checks)
// The production provider of kiln.internal.rider_recovery.destinations. It admits mortal riders (seat): real players
// while player carry is on (the default since 0.2.0-dev.33.21; kiln.json "riding": {"playerCarry": false} turns it
// off) and, on a disposable lab with the lab-only marker, kiln.labbot bots (below). It implements bounded forced
// recovery for riders that hold core protection: the candidate ladder's searches, one guarded stock move at a time,
// and native verification after each move.
#include "rider_identity.h"
#include "attachment_core.h"
#include "attachment_rider.h"
#include "kiln_world_rides_internal.h"
#include "rider_airborne.h"
#include "rider_carry_settings.h"
#include "rider_fall_internal.h"
#include "rider_landing.h"
#include "rider_landing_checks.h"
#include "rider_recovery_destinations.h"
#include "rider_recovery_teleport.h"
#include "services/kiln_labbot.h"
#include "world_internal.h"
#include "wraps.h"

#include <array>
#include <atomic>
#include <cmath>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <string>

namespace kw {
namespace {

using landing::Candidate;
using landing::Verdict;
using recover::Destination;
using recover::Live;
using recover::Place;

constexpr uint32_t kServer = KILN_WORLD_SERVER;
constexpr uint32_t kActor = 0x009e8b34u;
// Steps after a confirmed stock move within which verified standing must be reached (about 2.5 s at 47 steps/s).
constexpr uint64_t kSettleSteps = 120;
// Consecutive verified steps for standing, at a destination or in place, without the body moving between them:
// the stock resolver lifts a shallow penetration a few centimetres a step, which must not pass as standing.
constexpr uint32_t kClears = 5;
constexpr double kStill = 0.01;

struct Agent {
    KilnAttachmentKey key{};
    bool searching = false;
    size_t look_index = 0;     // next offset for a nearby probe deferred by a shared query budget
    Destination route = Destination::Nearby;
    uint32_t count = 0, index = 0;
    bool probing = false;      // incremental Nearby start() in progress; resumes on RayBudget without recasting
    uint32_t probe_index = 0;  // next nearby_offsets index to probe when resuming start()
    bool slab = false;  // the current escape candidate still needs its support contact
    std::array<Candidate, 19> list{};  // the larger of the nearby offsets and the escape heights
    static_assert(landing::nearby_offsets.size() <= std::tuple_size_v<decltype(list)>,
                  "Agent::list must hold every nearby offset");
    enum class Move { Idle, Moving, Retry, Settling, Done, Failed } move = Move::Idle;
    uint32_t retries = 0;      // same-destination resubmissions after a transient final-revalidation refusal
    uint64_t protection = 0;   // the rider's fall protection, for a resubmission
    uint32_t exit_clock = 0;   // the first exit request, including across ladder and retry steps
    Candidate target{};
    uint64_t ticket = 0, moved_step = 0, verified_step = 0, here_step = 0;
    uint32_t clears = 0, here_clears = 0;
    uint64_t held = 0;  // settle steps a query budget held the verification back (they do not count against the move)
    KilnVec3 last{}, here_last{};
    bool have_start = false;  // the look found the rider inside something, under the creature they got off
    KilnVec3 start{};         // that creature's feet then: the searches start there (landing::free_start)
    bool have_blocker = false;
    int64_t blocker[3]{};
    const char* reason = "";
    const char* waiting = "";       // the last Pending reason logged while settling
    const char* here_waiting = "";  // the last reason logged while waiting to stand in place
};

std::array<Agent, 16> agents;

template<class T>
const T* service(std::string_view name, uint32_t version) {
    const auto* table = static_cast<const T*>(g_api->service(kstr(name), version));
    return table && table->header.size >= sizeof(T) ? table : nullptr;
}

bool same(const KilnAttachmentKey& a, const KilnAttachmentKey& b) {
    return a.entity == b.entity && a.generation == b.generation && a.world == b.world &&
           a.player_session == b.player_session;
}

Agent* agent_for(const KilnAttachmentKey& key, bool create) {
    Agent* free = nullptr;
    for (auto& a : agents) {
        if (a.key.entity && same(a.key, key)) return &a;
        if (!a.key.entity && !free) free = &a;
    }
    if (!create || !free) return nullptr;
    *free = {};
    free->key = key;
    return free;
}

uint64_t step_now() {
    KilnTickInfo tick{};
    tick.size = sizeof tick;
    return g_api->tick_info(&tick) == KILN_OK && tick.world_kind == kServer ? tick.step : 0;
}

bool phase_ok() { return g_api->on_tick_thread() && !in_program(); }

void log_move(const char* what, const Agent& a, const char* why) {
    const auto& f = a.target.feet;
    KW_I("rider recovery: rider %u %s at (%.2f, %.2f, %.2f) route %u%s%s", a.key.entity, what, fixed_to_m(f[0]),
         fixed_to_m(f[1]), fixed_to_m(f[2]), static_cast<unsigned>(a.target.route), why && *why ? ": " : "",
         why ? why : "");
}

// ---- mortal admission: who may be a rider (attachment_rider.h) ----
// Two sources, fixed when kiln.world starts:
// - players: player carry, on by default since 0.2.0-dev.33.21 (dev.33 plan D8, owner 12-19). A server owner turns it
//   off with kiln.json "riding": {"playerCarry": false} (rider_carry_settings.h). A real player is admitted by the game's
//   own player record: the live input session and the roster's in-game record for the exact key.
// - lab: the M1 bot-ride qualification. <kiln data>/kiln.world/rider-mortal-admission-lab must exist when kiln.world
//   starts, and kiln.labbot must be available at every admission (kiln.json policy "any" and kiln.net's lab port;
//   deploy-server.sh installs kiln-labbot only on such a lab). A player's server has neither.
// Either way the request's keys come from kiln.attachments.open under the qualified lifetime ledger, and the realm
// proofs take the rider's identity from the same service.
constexpr char kLabAdmissionMarker[] = "rider-mortal-admission-lab";
bool lab_marker = false;     // read once, when kiln.world starts
bool player_carry = true;    // read once, when kiln.world starts (kiln.json riding.playerCarry)
bool guard_primed = false;   // this server world's stock teleport guard is installed
std::atomic<bool> riders_expected{false};  // a mod boards riders (kiln.internal.world.rides, from Kiln.Host)

bool lab_available() {
    const auto* bots = attachments::lab_bots(g_api);
    KilnLabBotStatus status{};
    status.size = sizeof status;
    return bots && bots->header.size >= offsetof(KilnLabBotApi, status) + sizeof(bots->status) && bots->status && bots->status(&status) == KILN_OK && status.available;
}

bool marker_present() {
    char buf[1024];
    size_t n = 0;
    if (!g_api->path || g_api->path(KILN_PATH_DATA, buf, sizeof buf, &n) != KILN_OK || !n || n > sizeof buf) return false;
    std::error_code ec;
    const auto dir = std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(buf), n)) / "kiln.world";
    return std::filesystem::is_regular_file(dir / kLabAdmissionMarker, ec);
}

bool lab_admission_open() { return lab_marker && lab_available(); }

attachments::RiderAdmission admission() { return {lab_admission_open(), player_carry}; }

std::string kiln_json() {
    char buf[1024];
    size_t n = 0;
    if (!g_api->path || g_api->path(KILN_PATH_KILN, buf, sizeof buf, &n) != KILN_OK || !n || n > sizeof buf) return {};
    std::error_code ec;
    const auto file = std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(buf), n)) / "kiln.json";
    if (!std::filesystem::is_regular_file(file, ec) || std::filesystem::file_size(file, ec) > (1u << 20)) return {};
    std::ifstream in(file, std::ios::binary);
    return in ? std::string(std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>()) : std::string{};
}

// A refused admission says why in kiln.log, once per reason and rider until another reason or rider comes up.
void refused(const KilnAttachmentKey& child, const char* why) {
    static KilnEntity last_rider = 0;
    static const char* last_why = nullptr;
    if (last_rider == child.entity && last_why == why) return;
    last_rider = child.entity;
    last_why = why;
    KW_I("rider recovery: rider %u not admitted: %s", child.entity, why);
}

bool KILN_CALL seat(const KilnAttachmentRequest* r) {
    if (!r || r->size < sizeof *r || !phase_ok() ||
        !r->parent.entity || !r->child.entity || !r->parent.world || r->parent.world != r->child.world ||
        r->parent.world != game_world_session(kServer) || r->parent.entity == r->child.entity || r->reserved ||
        !r->parent.generation || !r->child.generation || !attachments::valid_offset(r->offset)) return false;
    const bool root = r->target == KILN_ATTACH_TARGET_ROOT && !r->point && r->flags == KILN_ATTACH_INHERIT_SCALE;
    const bool point = r->target == KILN_ATTACH_TARGET_POINT && r->point < attachments::kSlotCount && !r->flags;
    if (!root && !point) return false;
    const auto open = admission();
    if (!open.any()) {
        refused(r->child, player_carry ? "no rider source is open" :
            "player carry is off on this server (kiln.json \"riding\": {\"playerCarry\": false})");
        return false;
    }
    attachments::AdmittedRider rider{};
    if (!attachments::admitted_rider(r->child, open, attachments::lab_bots(g_api), attachments::rider_players(g_api),
                                     attachments::rider_player_state(g_api), &rider)) {
        refused(r->child, open.players ? "not the exact in-game player of this request (player record, input session "
                                         "or session stamp did not match, or kiln.labbot lists the slot)"
                                       : "not the exact in-game lab bot of this request (player carry is off)");
        return false;
    }
    return true;
}

Live KILN_CALL live(const KilnAttachmentKey* r) {
    if (!r || !phase_ok()) return Live::Unknown;
    if (game_world_session(kServer) != r->world) return Live::WorldEnded;
    KilnObjectRef ref{};
    const auto rc = core_entity_open(r->world, r->entity, &ref);
    if (entity_replaced(rc, ref, r->generation))
        return Live::Replaced;
    if (rc != KILN_OK) return Live::Unknown;
    const auto session = rider_identity::player(g_api, r->entity, r->player_session);
    if (session == rider_identity::Identity::gone) return Live::Replaced;
    if (session != rider_identity::Identity::same) return Live::Unknown;
    if (!F.dead || L.actor_state < 0) return Live::Unknown;
    uint32_t size = 0;
    const auto* actor = static_cast<const uint8_t*>(component(r->entity, kActor, &size));
    uint64_t flags = 0;
    if (!actor || static_cast<uint32_t>(L.actor_state) + 8 > size || !seh_copy(&flags, actor + L.actor_state, sizeof flags))
        return Live::Unknown;
    return (flags >> 7) & 1 ? Live::Dead : Live::Same;
}

bool KILN_CALL qualified(const KilnAttachmentKey* r) {
    const auto* fall = service<KilnRiderFallApi>(KILN_RIDER_FALL_SERVICE, KILN_RIDER_FALL_VERSION);
    const auto* stock = service<RiderRecoveryTeleportApi>(kRiderRecoveryTeleportService, kRiderRecoveryTeleportVersion);
    return r && phase_ok() && fall && fall->valid && stock && stock->ready && stock->ready();
}

bool representable(double metres) {
    return metres >= -2147483648.0 && metres < 2147483648.0; // native signed 32.32 position
}

Verdict nearby(const KilnAttachmentKey& key, const KilnVec3& at, size_t index, Candidate& c, const char** why) {
    const auto& d = landing::nearby_offsets[index];
    const KilnVec3 from{at.x + d[0], at.y + 0.5, at.z + d[1]};
    double hit = 0;
    const auto v = landing::ground(key, from, 4.0, &hit, why);
    if (v != Verdict::Clear) return v;
    if (!representable(from.x) || !representable(hit + landing::kGroundGap) || !representable(from.z))
        return *why = "InvalidPosition", Verdict::Unresolved;
    c.rider = key;
    c.route = Destination::Nearby;
    c.feet[0] = m_to_fixed(from.x);
    c.feet[1] = m_to_fixed(hit + landing::kGroundGap);
    c.feet[2] = m_to_fixed(from.z);
    return Verdict::Clear;
}

// Legacy v2 probe. Keep only the offset cursor across budget waits. No exit depends on it.
bool KILN_CALL can_place(const KilnAttachmentKey* r, Destination route, uint32_t) {
    if (!r || route != Destination::Nearby || !phase_ok()) return false;
    KilnVec3 at{};
    if (!landing::rider_position(*r, &at)) return false;
    auto* a = agent_for(*r, true);
    if (!a) return false;
    for (; a->look_index < landing::nearby_offsets.size(); ++a->look_index) {
        Candidate c{};
        const char* why = "";
        auto v = nearby(*r, at, a->look_index, c, &why);
        if (v == Verdict::Clear) v = landing::check(c, &why);
        if (v == Verdict::Pending) return false;
        if (v == Verdict::Clear && c.voxel_support) {
            a->look_index = 0;
            return true;
        }
    }
    a->look_index = 0;
    return false;
}

bool positive_contact(const char* why) {
    return why && (!std::strcmp(why, "ColliderInBody") || !std::strcmp(why, "VoxelInBody") ||
                   !std::strcmp(why, "EntityOriginInBody"));
}

void KILN_CALL moved(const KilnTeleportResult* result, void* user) {
    auto* a = static_cast<Agent*>(user);
    if (!a || !a->key.entity || result->request != a->ticket || a->move != Agent::Move::Moving) return;
    a->ticket = 0;
    if (result->status == KILN_TELEPORT_MOVED) {
        a->have_start = false;  // out of it: any later search starts at the rider again
        a->move = Agent::Move::Settling;
        a->moved_step = step_now();
        a->clears = 0;
        a->held = 0;
        a->waiting = "";
        log_move("moved", *a, "");
        return;
    }
    const char* why = landing::last_refusal();
    // A refusal for lack of budget did not find the destination blocked: check and submit it again (bounded).
    if (landing::transient_refusal(why) && a->retries < landing::kSameDestinationRetries) {
        ++a->retries;
        a->slab = false;
        a->move = Agent::Move::Retry;
        a->reason = why;
        log_move("move retried", *a, a->reason);
        return;
    }
    // The final revalidation or the worker proof refused the destination: only seed Escape above a blocked
    // destination (never behind a wall on PathBlocked or when abandoned/route changed).
    a->slab = false;
    a->move = Agent::Move::Failed;
    a->reason = (why && *why) ? why : "StockMoveRefused";
    if (positive_contact(why)) {
        a->have_blocker = true;
        std::copy(std::begin(a->target.feet), std::end(a->target.feet), a->blocker);
    }
    log_move("move refused", *a, a->reason);
}

bool budget_wait(const char* why) {
    return why && (!std::strcmp(why, "VolumeBudget") || !std::strcmp(why, "OriginBudget") ||
                   !std::strcmp(why, "OriginScanLimit"));
}

// One more verified step; restarts the count when the body moved since the previous one.
uint32_t still(uint32_t clears, KilnVec3& last, const KilnVec3& here) {
    if (!std::isfinite(here.x) || !std::isfinite(here.y) || !std::isfinite(here.z)) return 0;
    const bool moved = clears && (!(std::abs(here.x - last.x) <= kStill) || !(std::abs(here.y - last.y) <= kStill) ||
                                  !(std::abs(here.z - last.z) <= kStill));
    last = here;
    return moved ? 1 : clears + 1;
}

// In-place standing after placement stops allows horizontal walking across safe walkable ground while still rejecting
// vertical motion (falling or the stock resolver lifting a shallow penetration step by step).
uint32_t still_vertical(uint32_t clears, KilnVec3& last, const KilnVec3& here) {
    if (!std::isfinite(here.y)) return 0;
    const bool moved = clears && !(std::abs(here.y - last.y) <= kStill);
    last = here;
    return moved ? 1 : clears + 1;
}

// Builds the route's candidate list. Rays only; no volume query. For Nearby, resumes across RayBudget (Pending) from
// `probe_index` so a tight per-step ray budget never discards earlier offsets or livelocks start().
Place start(Agent& a, Destination route) {
    const bool resuming = a.probing && a.route == route && route == Destination::Nearby;
    a.searching = false;
    a.route = route;
    a.slab = false;
    a.reason = "";
    if (!resuming) {
        a.count = a.index = 0;
        a.probing = false;
        a.probe_index = 0;
    }
    KilnVec3 at{};
    const bool there = landing::rider_position(a.key, &at);
    if (a.have_start) at = a.start;
    if (!there || !representable(at.x) || !representable(at.y) || !representable(at.z)) {
        a.probing = false;
        a.probe_index = 0;
        a.count = 0;
        return a.reason = "RiderUnavailable", Place::Refused;
    }
    const int64_t here[3]{m_to_fixed(at.x), m_to_fixed(at.y), m_to_fixed(at.z)};
    if (route == Destination::Nearby) {
        a.probing = true;
        for (; a.probe_index < landing::nearby_offsets.size(); ++a.probe_index) {
            Candidate c{};
            const char* why = "";
            const auto v = nearby(a.key, at, a.probe_index, c, &why);
            if (v == Verdict::Pending) return a.reason = why, Place::Pending;
            if (v != Verdict::Clear) continue;
            std::copy(std::begin(here), std::end(here), c.base);
            c.has_start = a.have_start;
            c.start = a.start;
            a.list[a.count++] = c;
        }
        a.probing = false;
        a.probe_index = 0;
    } else if (route == Destination::Escape) {
        const int64_t* base = a.have_blocker ? a.blocker : here;
        for (const double h : landing::escape_heights()) {
            Candidate c{};
            c.rider = a.key;
            c.route = route;
            c.has_start = a.have_start;
            c.start = a.start;
            std::copy(base, base + 3, c.base);
            std::copy(base, base + 3, c.feet);
            const auto rise = m_to_fixed(h);
            if (c.feet[1] > INT64_MAX - rise) break;
            c.feet[1] += rise;
            a.list[a.count++] = c;
        }
    } else {
        const char* why = "";
        Candidate c{};
        if (landing::pad_near(a.key, &c, &why)) a.list[a.count++] = c;
        else a.reason = why;
    }
    if (!a.count) {
        KW_I("rider recovery: rider %u route %u has no candidate (%s)", a.key.entity, static_cast<unsigned>(route),
             a.reason && *a.reason ? a.reason : "none");
        return Place::Refused;
    }
    a.searching = true;
    return Place::Pending;
}

Place submit(Agent& a, Candidate& c, KilnHandle protection) {
    uint64_t ticket = 0;
    const auto rc = landing::move(c, protection, &moved, &a, &ticket);
    if (rc == KILN_OK) {
        a.searching = false;
        a.probing = false;
        a.probe_index = 0;
        a.slab = false;
        a.ticket = ticket;
        a.target = c;
        a.retries = 0;
        a.protection = protection;
        a.move = Agent::Move::Moving;
        log_move("move submitted", a, "");
        return Place::Accepted;
    }
    if (rc == KILN_ERR_UNAVAILABLE) {
        // Not now (a stale check, another move in flight, protection or realm not current): the next step checks the
        // candidate in full again. A slab answer that came more than a step after its check would otherwise resubmit
        // the same stale proof until the deadline.
        a.slab = false;
        return a.reason = "MoveUnavailable", Place::Pending;
    }
    a.reason = "MoveRefused";
    a.slab = false;
    ++a.index;
    return a.index < a.count ? Place::Pending : (a.searching = false, Place::Refused);
}

Place KILN_CALL place(const KilnAttachmentKey* r, Destination route, uint32_t exit_clock, KilnHandle protection) {
    if (!r || !phase_ok()) return Place::Pending;
    auto* a = agent_for(*r, true);
    if (!a) return Place::Pending;
    if (a->move == Agent::Move::Moving || a->move == Agent::Move::Retry || a->move == Agent::Move::Settling ||
        landing::moving()) return Place::Pending;
    a->move = Agent::Move::Idle;
    a->exit_clock = exit_clock;
    if (!a->searching || a->route != route) {
        const auto started = start(*a, route);
        if (started != Place::Pending || !a->searching) return started;
    }
    // One candidate per step: each complete check spends the shared one-per-step placement volume query.
    auto& c = a->list[a->index];
    const char* why = "";
    if (a->slab) {
        const auto v = landing::slab_support(c, &why);
        if (v == Verdict::Pending) return a->reason = why, Place::Pending;
        if (v == Verdict::Clear) return submit(*a, c, protection);
    } else {
        const auto v = landing::check(c, &why);
        if (v == Verdict::Pending) return a->reason = why, Place::Pending;
        if (v == Verdict::Clear) {
            if ((c.route == Destination::Escape || c.route == Destination::EngineDestination) && !c.voxel_support) {
                a->slab = true;
                return Place::Pending;
            }
            return submit(*a, c, protection);
        }
        if (route == Destination::Nearby && !a->have_blocker && positive_contact(why)) {
            a->have_blocker = true;
            std::copy(std::begin(c.feet), std::end(c.feet), a->blocker);
        }
    }
    a->reason = why;
    a->slab = false;
    KW_I("rider recovery: rider %u route %u candidate %u of %u rejected (%s)", r->entity, static_cast<unsigned>(route),
         a->index + 1, a->count, why ? why : "?");
    if (++a->index < a->count) return Place::Pending;
    a->searching = false;
    return Place::Refused;
}

// A transient refusal: the same destination, checked in full again (including slab support when not voxel-supported)
// and resubmitted (one volume check per step).
void retry(Agent& a) {
    if (landing::moving() || !phase_ok()) return;
    KilnTickInfo tick{};
    tick.size = sizeof tick;
    if (g_api->tick_info(&tick) != KILN_OK || tick.world_kind != kServer || !tick.step) return;
    if (tick.clock - a.exit_clock >= recover::DeadlineClocks) {
        a.move = Agent::Move::Failed;
        a.reason = "Deadline";
        return;
    }
    const char* why = "";
    const auto submit_retry = [&] {
        uint64_t ticket = 0;
        const auto rc = landing::move(a.target, a.protection, &moved, &a, &ticket);
        if (rc == KILN_ERR_UNAVAILABLE) {
            a.slab = false;
            return true;
        }
        if (rc == KILN_OK) {
            a.slab = false;
            a.ticket = ticket;
            a.move = Agent::Move::Moving;
            log_move("move resubmitted", a, "");
            return true;
        }
        why = "MoveRefused";
        return false;
    };
    if (a.slab) {
        const auto v = landing::slab_support(a.target, &why);
        if (v == Verdict::Pending) return;
        if (v == Verdict::Clear && submit_retry()) return;
    } else {
        a.target.prop_support = false;
        const auto v = landing::check(a.target, &why);
        if (v == Verdict::Pending) return;
        if (v == Verdict::Clear) {
            if ((a.target.route == Destination::Escape || a.target.route == Destination::EngineDestination) &&
                !a.target.voxel_support) {
                a.slab = true;
                return;
            }
            if (submit_retry()) return;
        }
    }
    a.slab = false;
    a.move = Agent::Move::Failed;
    a.reason = why;
    if (positive_contact(why)) {
        a.have_blocker = true;
        std::copy(std::begin(a.target.feet), std::end(a.target.feet), a.blocker);
    }
    log_move("retry refused", a, why);
}

bool KILN_CALL settled(const KilnAttachmentKey* r) {
    auto* a = r ? agent_for(*r, false) : nullptr;
    if (!a) return false;
    if (a->move == Agent::Move::Done) return true;
    if (a->move == Agent::Move::Retry) {
        retry(*a);
        return false;
    }
    if (a->move != Agent::Move::Settling || !phase_ok()) return false;
    const auto now = step_now();
    if (!now || a->verified_step == now) return false;
    a->verified_step = now;
    const char* why = "";
    landing::Probe probe{};
    const auto v = landing::verify(*r, &a->target, &why, &probe);
    if (v == Verdict::Clear) {
        a->clears = still(a->clears, a->last, probe.here);
        if (a->clears >= kClears) {
            a->move = Agent::Move::Done;
            log_move("verified standing", *a, "");
            return true;
        }
        // A clear probe while the rider is still moving spends the settle window.
    } else if (v == Verdict::Blocked) {
        a->move = Agent::Move::Failed;
        a->reason = why;
        a->have_blocker = true;
        std::copy(std::begin(a->target.feet), std::end(a->target.feet), a->blocker);
        log_move("failed native verification", *a, why);
        return false;
    } else {
        // A budget wait says nothing about the landing. Preserve the still count
        // and pause the settle window until the core's placement deadline.
        if (budget_wait(why)) ++a->held;
        else a->clears = 0;
        if (why && std::strcmp(why, a->waiting) != 0) {
            a->waiting = why;
            log_move("settling", *a, why);
        }
    }
    const uint64_t since = now - a->moved_step;
    if (since > a->held && since - a->held > kSettleSteps) {
        a->move = Agent::Move::Failed;
        a->reason = "NotSettled";
        a->have_blocker = true;
        std::copy(std::begin(a->target.feet), std::end(a->target.feet), a->blocker);
        log_move("did not settle", *a, why);
    }
    return false;
}

bool KILN_CALL placement_refused(const KilnAttachmentKey* r) {
    auto* a = r ? agent_for(*r, false) : nullptr;
    if (!a || a->move != Agent::Move::Failed) return false;
    a->move = Agent::Move::Idle;
    return true;
}

landing::Left left_of(const KilnAttachmentKey* left, bool in_air) {
    return left ? landing::Left{*left, in_air} : landing::Left{};
}

bool KILN_CALL standing_here(const KilnAttachmentKey* r, const KilnAttachmentKey* left, bool left_in_air) {
    auto* a = r ? agent_for(*r, true) : nullptr;
    if (!a || !phase_ok() || a->move == Agent::Move::Moving || a->move == Agent::Move::Retry) return false;
    const auto now = step_now();
    if (!now || a->here_step == now) return false;
    a->here_step = now;
    const char* why = "";
    landing::Probe probe{};
    const auto v = landing::verify(*r, nullptr, &why, &probe, left_of(left, left_in_air));
    if (v == Verdict::Clear) {
        a->here_waiting = "";
        return (a->here_clears = still_vertical(a->here_clears, a->here_last, probe.here)) >= kClears;
    }
    if (!budget_wait(why)) a->here_clears = 0;
    if (why && *why && std::strcmp(why, a->here_waiting) != 0) {
        a->here_waiting = why;
        KW_I("rider recovery: rider %u waiting to stand: %s", r->entity, why);
    }
    return false;
}

// The core finished the recovery or stopped placing the rider: drop the search and any same-destination resubmission, and
// abandon a move still in flight so its final revalidation refuses it.
void KILN_CALL forget(const KilnAttachmentKey* r) {
    auto* a = r ? agent_for(*r, false) : nullptr;
    if (!a) return;
    if (a->move == Agent::Move::Moving) landing::abandon(a->ticket);
    *a = {};
}

bool KILN_CALL on_ground(const KilnAttachmentKey* r, const KilnAttachmentKey* left, bool left_in_air) {
    return r && phase_ok() && landing::grounded(*r, left_of(left, left_in_air));
}

kw::recover::Body KILN_CALL look(const KilnAttachmentKey* r, const KilnAttachmentKey* left, const KilnAttachmentKey* others,
                                 uint32_t count) {
    if (!r || !phase_ok()) return recover::Body::Unknown;
    const char* why = "";
    const auto body = landing::clear_body(*r, left_of(left, true), others, others ? count : 0, &why);
    if (body != recover::Body::Stuck) return body;
    auto* a = agent_for(*r, true);
    if (a) a->have_start = landing::free_start(*r, left_of(left, true), &a->start);
    KW_I("rider recovery: rider %u is inside something (%s): it is placed as on the ground%s", r->entity, why,
         a && a->have_start ? ", from the feet of the creature above it" : "");
    return body;
}

constexpr RiderRecoveryDestinationsApi api{
    {sizeof(RiderRecoveryDestinationsApi), kRiderRecoveryDestinationsVersion},
    &seat, &live, &qualified, &can_place, &place, &settled, &placement_refused, &standing_here, &forget, &on_ground, &look,
};

void KILN_CALL expect_riders() { riders_expected.store(true, std::memory_order_release); }

constexpr KilnWorldRidesInternalApi rides_api{
    {sizeof(KilnWorldRidesInternalApi), KILN_WORLD_RIDES_INTERNAL_VERSION}, &expect_riders};

}  // namespace

void rider_recovery_provider_ready() {
    lab_marker = marker_present();
    KilnBuildInfo build{};
    build.size = sizeof build;
    const bool server_side = !g_api->build_info || g_api->build_info(&build) != KILN_OK || build.side == KILN_SIDE_SERVER;
    const auto carry = rider_settings::carry(kiln_json(), server_side);
    player_carry = carry.players;
    // kiln.creature_control asks for both through kiln.internal.world.airborne before it lets a ridden creature fly.
    airborne::set_riding((carry.players ? KILN_WORLD_RIDING_CARRY : 0u) | (carry.flight ? KILN_WORLD_RIDING_FLIGHT : 0u));
    if (!carry.note.empty()) KW_W("rider recovery: kiln.json: %s", carry.note.c_str());
    if (!carry.flight)
        KW_I("rider recovery: player flight is off on this server (kiln.json \"riding\": {\"playerFlight\": false})");
    guard_primed = false;
    if (g_api->register_service(g_owner, kstr(kRiderRecoveryDestinationsService), &api) != KILN_OK)
        KW_W("rider recovery: the destinations provider could not register");
    if (g_api->register_service(g_owner, kstr(KILN_WORLD_RIDES_INTERNAL_SERVICE), &rides_api) != KILN_OK)
        KW_W("rider recovery: the rides table could not register: a ride's hooks go in when its first rider sits");
}

// The server world stopped: its stock teleport guard ended with it.
void rider_recovery_provider_stop() {
    agents = {};
    guard_primed = false;
}

// Every server Pre. With an admission source open (player carry, or a marked lab), install the stock teleport guard now
// (its wrap is active a step after the first request) instead of on the first rider's readiness check, which would
// refuse the first admission after a start. With none open nothing here touches the stock teleport program, so a server
// with player carry off keeps its one REPLACE slot.
void rider_recovery_provider_pre() {
    if (guard_primed || !phase_ok()) return;
    const auto open = admission();
    if (!open.any()) return;
    const auto* stock = service<RiderRecoveryTeleportApi>(kRiderRecoveryTeleportService, kRiderRecoveryTeleportVersion);
    if (!stock || !stock->ready || !stock->ready()) return;
    guard_primed = true;
    KW_I("rider recovery: mortal admission open (%s%s%s): the stock teleport guard is installed (step %llu)",
         open.players ? "players" : "", open.players && open.lab ? ", " : "", open.lab ? "LAB bots" : "",
         static_cast<unsigned long long>(step_now()));
}

// The lab-only admission marker was present when kiln.world started (kiln.labbot is still checked per admission).
bool rider_recovery_lab_admission() { return lab_marker; }

// Player carry as kiln.world started (kiln.json riding.playerCarry, on by default).
bool rider_recovery_player_carry() { return player_carry; }

// Kiln.Host said that an admitted mod boards riders.
bool rider_recovery_riders_expected() { return riders_expected.load(std::memory_order_acquire); }

// This server world's stock teleport guard answered ready in a Pre with an admission source open.
bool rider_recovery_guard_primed() { return guard_primed; }

// The sources that may admit a new rider now (the lab source also needs kiln.labbot available at this moment).
attachments::RiderAdmission rider_recovery_admission() { return admission(); }

}  // namespace kw
