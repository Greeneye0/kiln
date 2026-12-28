// SPDX-License-Identifier: MIT
#include "attachment_safety.h"
#include "attachment_rider.h"
#include "rider_airborne.h"
#include "rider_fall_internal.h"
#include "rider_recovery_destinations.h"
#include "rider_recovery_drill.h"
#include "rider_rock_check.h"
#include "../../core/src/entity_stamp.h"
#include "services/kiln_caps.h"
#include "services/kiln_labbot.h"
#include "services/kiln_players.h"
#include "world_internal.h"
#include "wraps.h"

#include <array>
#include <filesystem>
#include <string>
#include <string_view>

namespace kw {
namespace rider_realm {
void set_lab_player(bool (*check)(const KilnAttachmentKey&));
}
void rider_recovery_provider_pre();
bool rider_recovery_lab_admission();
bool rider_recovery_player_carry();
bool rider_recovery_guard_primed();
attachments::RiderAdmission rider_recovery_admission();
bool rider_recovery_riders_expected();
bool attachments_root_ready();

namespace {

using recover::Body;
using recover::Destination;
using recover::Key;
using recover::Live;
using recover::Outcome;
using recover::Place;

recover::Recovery recovery;
uint32_t last_clock = 0;

KilnStr ks(std::string_view name) { return {name.data(), name.size()}; }

template <typename T>
const T* table(std::string_view name, uint32_t version) {
    const auto* p = static_cast<const T*>(g_api->service(ks(name), version));
    return p && p->header.size >= sizeof(T) ? p : nullptr;
}

Key of(const KilnAttachmentKey& key) {
    return {key.entity, key.generation, key.world, key.player_session};
}

KilnAttachmentKey of(const Key& key) {
    return {key.child, key.generation, key.world, key.player_session};
}

recover::Seat seat_of(const KilnAttachmentRequest& request) {
    return {of(request.parent), request.target, request.flags, request.point};
}

struct Frame {
    const RiderRecoveryDestinationsApi* destinations;
    const KilnRiderFallApi* fall;
    // The sources that may admit an unbound rider through this frame (only begin admits; a bound rider never needs it).
    attachments::RiderAdmission open{};

    bool present() const {
        return fall && fall->begin && fall->valid && fall->release && fall->set_falling && destinations &&
            destinations->seat && destinations->live && destinations->qualified && destinations->place &&
            destinations->settled && destinations->placement_refused && destinations->standing_here &&
            destinations->forget && destinations->on_ground && destinations->look;
    }
    bool qualified(const Key& key) const {
        const auto rider = of(key);
        return destinations->qualified(&rider);
    }
    Live live(const Key& key) const {
        if (game_world_session(KILN_WORLD_SERVER) != key.world) return Live::WorldEnded;
        const auto rider = of(key);
        return destinations->live(&rider);
    }
    // The exact admitted rider: unbound, admit it from the open sources (binding its identity); bound, check it against
    // its own source. A complete read that shows another rider is Replaced; an outage is Unknown (never moved).
    Live live(const Key& key, rider_identity::AdmittedRider& rider) const {
        const auto state = live(key);
        if (state != Live::Same) return state;
        bool replaced = false;
        if (attachments::admitted_rider(of(key), rider.bound() ? attachments::RiderAdmission{} : open,
                                        attachments::lab_bots(g_api), attachments::rider_players(g_api),
                                        attachments::rider_player_state(g_api), &rider, false, &replaced))
            return Live::Same;
        return replaced ? Live::Replaced : Live::Unknown;
    }
    KilnHandle acquire(const Key& key, const rider_identity::AdmittedRider& rider) const {
        KilnHandle protection = 0;
        if (fall->begin(key.world, key.child, key.generation, key.player_session, &protection) != KILN_OK) return 0;
        if (rider_fall::bind_rider(protection, rider)) return protection;
        fall->release(protection);
        return 0;
    }
    bool protected_now(KilnHandle protection) const { return fall->valid(protection); }
    void release(KilnHandle protection) const { fall->release(protection); }
    void set_falling(KilnHandle protection, bool falling) const { fall->set_falling(protection, falling); }
    // What the flight controller last told kiln.world about the creature.
    bool in_air(const Key& creature) const { return airborne::in_air(creature.child, creature.generation); }
    Place place(const Key& key, Destination route, uint32_t exit_clock, KilnHandle protection) const {
        const auto rider = of(key);
        return destinations->place(&rider, route, exit_clock, protection);
    }
    bool settled(const Key& key) const {
        const auto rider = of(key);
        return destinations->settled(&rider);
    }
    bool placement_refused(const Key& key) const {
        const auto rider = of(key);
        return destinations->placement_refused(&rider);
    }
    bool standing_here(const Key& key, const Key& left, bool left_in_air) const {
        const auto rider = of(key), creature = of(left);
        return destinations->standing_here(&rider, left.child ? &creature : nullptr, left_in_air);
    }
    bool on_ground(const Key& key, const Key& left, bool left_in_air) const {
        const auto rider = of(key), creature = of(left);
        return destinations->on_ground(&rider, left.child ? &creature : nullptr, left_in_air);
    }
    Body look(const Key& key, const Key& left, const Key* others, uint32_t count) const {
        const auto rider = of(key), creature = of(left);
        std::array<KilnAttachmentKey, recover::MaxRiders> with{};
        for (uint32_t i = 0; i < count; ++i) with[i] = of(others[i]);
        return destinations->look(&rider, &creature, with.data(), count);
    }
    void forget(const Key& key) const {
        const auto rider = of(key);
        destinations->forget(&rider);
        KW_I("rider recovery: rider %u recovery finished", key.child);
    }
    // Placement is over: the provider drops the rider's placement state and refuses any move still in flight.
    void abandon(const Key& key) const {
        const auto rider = of(key);
        destinations->forget(&rider);
        KW_I("rider recovery: rider %u released where it is, with fall protection for the drop", key.child);
    }
};

Frame frame(attachments::RiderAdmission open = {}) {
    return {
        table<RiderRecoveryDestinationsApi>(kRiderRecoveryDestinationsService, kRiderRecoveryDestinationsVersion),
        table<KilnRiderFallApi>(KILN_RIDER_FALL_SERVICE, KILN_RIDER_FALL_VERSION),
        open,
    };
}

// Both private tables are static in kiln.world itself. Retain the endpoints for existing
// holds only. A failed service lookup never admits a rider or starts another move.
Frame cleanup{};
bool providers_present(const Frame& game, uint32_t clock) {
    if (game.present()) {
        cleanup = {game.destinations, game.fall};
        return true;
    }
    if (recovery.provider_lost(clock, cleanup))
        KW_E("rider recovery: provider lost; revoking carry authority and retaining current protection; new rides are "
             "held until every rider is off");
    return false;
}

// A recovery fault holds new rides only until every rider is off; then riding re-opens by itself, no restart.
void reopen_when_idle() {
    if (recovery.reopen_when_idle()) KW_I("rider recovery: every rider is off; new rides re-open");
}

bool now(KilnTickInfo& tick) {
    tick.size = sizeof tick;
    return g_api->tick_info(&tick) == KILN_OK && tick.world_kind == KILN_WORLD_SERVER && tick.step != 0;
}

bool edge() { return g_api->on_tick_thread() && !in_program(); }

bool in_care(KilnEntity rider) { return recovery.in_care(rider); }

// The game's check that starts its emergency teleport stays unhooked. Its row says whether the signature was found: if it
// says so and the hook doesn't hold all the same, it is lowered.
void rock_check_missing(const char* text) {
    KW_W("%s", text);
    const auto* caps = table<KilnCapsApi>(KILN_CAPS_SERVICE, KILN_CAPS_VERSION);
    if (caps && caps->report && g_api->feature(ks(rock_check::kRow)))
        caps->report(g_owner, ks(rock_check::kRow), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                     ks("the check could not be hooked"));
}

void arm_rock_check() {
    rock_check::arm(g_owner, {&g_world, L.world_storage, L.storage_kind, &in_care}, &rock_check_missing);
}

bool ride_hooks = false;  // a mod boards riders and one could be admitted: this process's ride hooks are wanted

KilnResult KILN_CALL begin(KilnOwner, KilnHandle relation, const KilnAttachmentRequest* req, KilnHandle* result) {
    if (!req || !result || req->size < sizeof *req) return KILN_ERR_INVALID_ARGUMENT;
    *result = 0;
    if (!edge()) return KILN_ERR_WRONG_THREAD;
    // seat() admitted this exact child from the open sources; begin binds the same source (the same order) to the slot
    // and the fall hold.
    auto game = frame(rider_recovery_admission());
    if (!providers_present(game, last_clock) || !game.destinations->seat(req)) return KILN_ERR_UNAVAILABLE;
    *result = recovery.begin(of(req->child), relation, game, seat_of(*req));
    if (!*result) return KILN_ERR_UNAVAILABLE;
    arm_rock_check();
    return KILN_OK;
}

bool KILN_CALL valid(KilnHandle token) { return recovery.worker_valid(token); }

bool KILN_CALL update(KilnHandle token, const KilnAttachmentRequest* req) {
    if (!edge() || !req || req->size < sizeof *req || !recovery.owns(token, of(req->child), seat_of(*req))) return false;
    auto game = frame();
    return providers_present(game, last_clock) && recovery.valid(token, game) && game.destinations->seat(req);
}

bool terminal_rider_loss(uint32_t reason) {
    return reason == KILN_ATTACH_CHILD_DIED || reason == KILN_ATTACH_CHILD_GONE ||
           reason == KILN_ATTACH_DISCONNECTED || reason == KILN_ATTACH_WORLD_ENDED;
}

// A voluntary exit Kiln refused says why in kiln.log, once per reason and rider (asking again with the same result adds
// nothing). Getting off needs only the exact admitted rider; there is no ground check.
void voluntary_refused(uint32_t rider, const char* why) {
    static uint32_t last_rider = 0;
    static const char* last_why = nullptr;
    if (!rider || (last_rider == rider && last_why == why)) return;
    last_rider = rider;
    last_why = why;
    KW_I("rider recovery: rider %u voluntary exit refused: %s", rider, why);
}

// The exit a mod chose through kiln.attachments end_as, or a teleport: the player gets off, as with VOLUNTARY, and LetGo
// keeps no hold.
KilnResult KILN_CALL prepare_exit(KilnHandle token, uint32_t exit) {
    if (!edge()) return KILN_ERR_WRONG_THREAD;
    if (exit > KILN_ATTACH_EXIT_LET_GO && exit != KILN_ATTACH_EXIT_TELEPORTED) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t rider = recovery.rider_of(token);
    KilnTickInfo tick{};
    auto game = frame();
    const auto clock = now(tick) ? tick.clock : last_clock;
    const bool present = providers_present(game, clock);
    if (recovery.prepare_exit(token, exit, clock, present ? game : cleanup)) return KILN_OK;
    voluntary_refused(rider, "the rider is no longer the exact admitted rider");
    return KILN_ERR_UNAVAILABLE;
}

KilnResult KILN_CALL prepare_end(KilnHandle token, uint32_t reason) {
    if (!edge()) return KILN_ERR_WRONG_THREAD;
    const uint32_t rider = recovery.rider_of(token);
    KilnTickInfo tick{};
    const bool forced = reason != KILN_ATTACH_VOLUNTARY;
    auto game = frame();
    const auto clock = now(tick) ? tick.clock : last_clock;
    const bool present = providers_present(game, clock);
    auto& current = present ? game : cleanup;
    if (terminal_rider_loss(reason))
        return recovery.end_terminal(token, current) ? KILN_OK : KILN_ERR_UNAVAILABLE;
    if (recovery.prepare(token, forced, clock, current)) return KILN_OK;
    // A refused voluntary exit: the exact admitted rider is not valid now (prepare already revoked or ended it).
    if (!forced) voluntary_refused(rider, "the rider is no longer the exact admitted rider");
    return KILN_ERR_UNAVAILABLE;
}

void KILN_CALL complete_end(KilnHandle token, uint32_t reason) {
    if (!edge()) return;
    // A stopping world's rider gets nothing back: no game memory is touched.
    if (reason == KILN_ATTACH_WORLD_ENDED) return recovery.detached(token);
    KilnTickInfo tick{};
    auto game = frame();
    const bool present = providers_present(game, now(tick) ? tick.clock : last_clock);
    recovery.detached(token, present ? game : cleanup);
}

bool drill_registered = false, drill_primed = false;
bool lab_available();

// attachments.player: whether a new mortal rider can be admitted now, and if not, why. Mods check it before offering a
// seat; RideSeats.Board refuses with ProtectionUnavailable unless it is available. A session row (kiln_caps.h): pending
// from kiln.world's start (before mods load) until a server world decides it, and again when the world stops or while
// the stock teleport guard is still installing. Reported on change only.
constexpr std::string_view kPlayerRow = "attachments.player";
std::string admission_reported = "not reported";
uint32_t admission_reason = ~0u;

void report_admission(std::string_view why, uint32_t reason) {
    const auto* caps = table<KilnCapsApi>(KILN_CAPS_SERVICE, KILN_CAPS_VERSION);
    if (!caps || !caps->report || (why == admission_reported && reason == admission_reason)) return;
    const uint32_t state = why.empty() ? KILN_CAP_AVAILABLE
                         : reason == KILN_CAP_REASON_SESSION ? KILN_CAP_PENDING : KILN_CAP_UNAVAILABLE;
    if (caps->report(g_owner, ks(kPlayerRow), state, reason, ks(why)) != KILN_OK) return;
    admission_reported = why;
    admission_reason = reason;
}

// What keeps every body off a seat in this world, a rider's too: the entity lifetime ledger is off (its observers failed at the
// start), or attachments.root isn't there. attachments.cpp decides its row in its own Pre, a moment after this one: pending until
// then. True: reported.
bool report_no_seat() {
    if (const char* why = lifetime_refusal()) {
        const bool observers = g_api->feature && g_api->feature(ks("qualified/world.entity_incarnation"));
        report_admission(std::string(observers ? "nobody can get on a seat until the next start, Kiln can't follow which creature is which: "
                                               : "nobody can get on a seat on this game build, Kiln can't follow which creature is which: ") + why,
                         observers ? KILN_CAP_REASON_FAULTED : KILN_CAP_REASON_POLICY);
        return true;
    }
    if (attachments_root_ready()) return false;
    const auto* caps = table<KilnCapsApi>(KILN_CAPS_SERVICE, KILN_CAPS_VERSION);
    KilnCapRow row{};
    row.size = sizeof row;
    if (caps && caps->find && caps->find(ks("attachments.root"), &row) == KILN_OK && row.state == KILN_CAP_UNAVAILABLE)
        report_admission("nobody can get on a seat in this world: " + std::string(row.text.ptr ? row.text.ptr : "", row.text.len), row.reason);
    else
        report_admission("the world is starting: its seats aren't ready yet", KILN_CAP_REASON_SESSION);
    return true;
}
constexpr std::string_view kNoServerWorld = "no server world is running";

void report_admission(const Frame& game) {
    const auto open = rider_recovery_admission();
    if (!open.any())
        return report_admission(rider_recovery_player_carry() ? "no rider source is open"
            : "player carry is off on this server (kiln.json \"riding\": {\"playerCarry\": false})",
            KILN_CAP_REASON_POLICY);
    if (!game.present())
        return report_admission("rider fall protection or the recovery destinations provider is missing",
                                KILN_CAP_REASON_SERVICE_MISSING);
    if (!rider_fall::ready())
        return report_admission("rider fall protection is unavailable (see world.rider_fall)",
                                KILN_CAP_REASON_SYMBOL_MISSING);
    if (report_no_seat()) return;
    // The provider installs the guard in the first server Pre with a source open; each admission still asks it again.
    if (!rider_recovery_guard_primed())
        return report_admission("the stock teleport guard is not installed yet", KILN_CAP_REASON_SESSION);
    if (recovery.faulted())
        return report_admission("a recovery fault holds new rides until every rider is off", KILN_CAP_REASON_FAULTED);
    report_admission({}, KILN_CAP_REASON_NONE);
    // A mod boards riders (kiln.internal.world.rides): now that one could be admitted, the ride's hooks go in here, at
    // the server's start, and not in the first ride's step. Each does nothing until somebody sits. attachments.cpp and
    // rider_focus.cpp put theirs in on the same answer, in their own Pres of this step. A world without attachments.root
    // doesn't get here: nobody can be seated there.
    if (!ride_hooks && rider_recovery_riders_expected()) {
        ride_hooks = true;
        arm_rock_check();
    }
}

void KILN_CALL pre(const KilnTickInfo* tick, void*) {
    if (!tick || tick->world_kind != KILN_WORLD_SERVER) return;
    last_clock = tick->clock;
    // With an admission source open (player carry or a marked lab) the stock teleport guard installs in the first
    // server Pre (a no-op otherwise).
    rider_recovery_provider_pre();
    // Lab drill only: the stock teleport guard installs its wrap on first use and is ready a step later, so the
    // first start after a server start would be refused once. Ask only while kiln.labbot is available until ready.
    if (drill_registered && !drill_primed && lab_available()) {
        const auto game = frame();
        drill_primed = game.present() && game.qualified(Key{});
    }
    if (recovery.empty()) {
        reopen_when_idle();
        return report_admission(frame());
    }
    auto game = frame();
    const bool present = providers_present(game, tick->clock);
    const bool already_faulted = recovery.faulted();
    recovery.tick(tick->clock, present ? game : cleanup);
    if (!already_faulted && recovery.faulted())
        KW_E("rider recovery: fall protection was lost during a recovery; new rides are held until every rider is off");
    reopen_when_idle();
    report_admission(game);
}

void KILN_CALL world_event(const KilnWorldEvent* event, void*) {
    if (event && event->kind == KILN_WORLD_SERVER && event->event == KILN_WORLD_STOPPING) {
        drill_primed = false;
        recovery.world_stopped();
        cleanup = {};
        report_admission(kNoServerWorld, KILN_CAP_REASON_SESSION);
    }
}

constexpr KilnAttachmentSafetyApi safety{
    {sizeof(KilnAttachmentSafetyApi), KILN_ATTACHMENT_SAFETY_VERSION}, &begin, &valid, &update, &prepare_end, &complete_end,
    &prepare_exit,
};

// ---- the lab-only drill ---------------------------------------------------------------------------------------------

KilnHandle drill_relation = 0;

bool lab_available() {
    const auto* bots = attachments::lab_bots(g_api);
    KilnLabBotStatus status{};
    status.size = sizeof status;
    return bots && bots->header.size >= offsetof(KilnLabBotApi, status) + sizeof(bots->status) && bots->status && bots->status(&status) == KILN_OK && status.available;
}

// Lab drill only. While the entity lifetime hold keeps kiln.attachments closed, the rider realm proof checks the
// drill rider's player identity directly: the exact live player record in the server world (its session stamp)
// and the entity's current generation. Installed only with the drill switch, and answers only while kiln.labbot is
// available (policy any and a lab port), so it never stands in on a player's server.
bool lab_player(const KilnAttachmentKey& key) {
    if (!lab_available()) return false;
    const auto* players = table<KilnPlayersApi>(KILN_PLAYERS_SERVICE, KILN_PLAYERS_VERSION);
    const uint64_t world = game_world_session(KILN_WORLD_SERVER);
    if (!players || !players->status || !players->get || !world || key.world != world ||
        !key.entity || key.entity > kiln::entitystamp::kMaxPlayerId) return false;
    KilnPlayersStatus status{};
    status.size = sizeof status;
    if (players->status(&status) != KILN_OK || status.source != KILN_PLAYERS_SOURCE_RECORDS || !status.layout_ok ||
        status.world != g_api->world(KILN_WORLD_SERVER)) return false;
    KilnPlayer player{};
    player.size = sizeof player;
    if (players->get(key.entity, &player) != KILN_OK || !(player.flags & KILN_PLAYER_FROM_RECORDS) ||
        player.entity != key.entity || !player.handle || player.slot + 1 != key.entity ||
        player.state != KILN_PLAYER_IN_GAME ||
        kiln::entitystamp::player(player.handle, player.joined_step) != key.player_session) return false;
    KilnObjectRef ref{};
    ref.size = sizeof ref;
    return t_entity_open(g_owner, g_owner, KILN_WORLD_SERVER, world, key.entity, &ref) == KILN_OK &&
           ref.generation == key.generation;
}

bool drill_switch() {
    char buf[1024];
    size_t n = 0;
    if (!g_api->path || g_api->path(KILN_PATH_DATA, buf, sizeof buf, &n) != KILN_OK || !n || n > sizeof buf) return false;
    std::error_code ec;
    const auto dir = std::filesystem::path(std::u8string(buf, buf + n)) / "kiln.world";
    return std::filesystem::is_regular_file(dir / "rider-recovery-drill", ec);
}

KilnResult KILN_CALL drill_start(const KilnAttachmentKey* rider, uint32_t still_attached, KilnHandle* token) {
    if (!rider || !token) return KILN_ERR_INVALID_ARGUMENT;
    *token = 0;
    if (!edge()) return KILN_ERR_WRONG_THREAD;
    if (!lab_available()) return KILN_ERR_UNAVAILABLE;
    KilnTickInfo tick{};
    // The drill's rider is always the exact lab bot: its frame opens only the lab source.
    auto game = frame({true, false});
    if (!now(tick) || !providers_present(game, tick.clock) ||
        !attachments::lab_rider(*rider, attachments::lab_bots(g_api),
                                attachments::rider_player_state(g_api)))
        return KILN_ERR_UNAVAILABLE;
    // A relation handle no attachment can produce: the drill's high bit.
    const auto handle = recovery.begin(of(*rider), (1ull << 63) | ++drill_relation, game);
    if (!handle) {
        // Say why, so a refused drill start is never ambiguous in the fixture logs.
        const auto key = of(*rider);
        KilnHandle probe = 0;
        const auto fall = game.fall->begin(key.world, key.child, key.generation, key.player_session, &probe);
        if (fall == KILN_OK) game.fall->release(probe);
        KW_I("rider recovery drill: start refused for rider %u (sealed %d, live %u, qualified %d, fall protection rc %d)",
             rider->entity, recovery.faulted() ? 1 : 0, static_cast<unsigned>(game.live(key)), game.qualified(key) ? 1 : 0,
             static_cast<int>(fall));
        return KILN_ERR_UNAVAILABLE;
    }
    if (!recovery.prepare(handle, true, tick.clock, game)) return KILN_ERR_UNAVAILABLE;
    if (!still_attached) recovery.detached(handle);
    KW_I("rider recovery drill: forced recovery %llu started for rider %u (%s)", static_cast<unsigned long long>(handle),
         rider->entity, still_attached ? "removal unconfirmed" : "removed");
    *token = handle;
    return KILN_OK;
}

KilnResult KILN_CALL drill_exit(KilnHandle token, uint32_t reason) {
    if (!edge()) return KILN_ERR_WRONG_THREAD;
    if (!lab_available()) return KILN_ERR_UNAVAILABLE;
    return prepare_end(token, reason ? reason : static_cast<uint32_t>(KILN_ATTACH_FORCED));
}

KilnResult KILN_CALL drill_detached(KilnHandle token) {
    if (!edge()) return KILN_ERR_WRONG_THREAD;
    if (!lab_available()) return KILN_ERR_UNAVAILABLE;
    complete_end(token, KILN_ATTACH_OWNER_UNLOADED);
    return KILN_OK;
}

uint32_t KILN_CALL drill_outcome(KilnHandle token, uint32_t* moves) {
    if (!edge() || !lab_available()) {
        if (moves) *moves = 0;
        return static_cast<uint32_t>(Outcome::None);
    }
    if (moves) *moves = recovery.moves(token);
    return static_cast<uint32_t>(recovery.outcome(token));
}

bool KILN_CALL drill_faulted() { return !edge() || !lab_available() || recovery.faulted(); }

KilnResult KILN_CALL drill_reset() {
    if (!edge()) return KILN_ERR_WRONG_THREAD;
    if (!lab_available()) return KILN_ERR_UNAVAILABLE;
    return recovery.reset_fault_for_lab() ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

void KILN_CALL drill_seam(landing::SeamFn fn, void* user) {
    if (edge() && lab_available()) landing::set_lab_seam(fn, user);
}

uint32_t KILN_CALL drill_probe(const KilnAttachmentKey* rider, uint32_t mode, landing::Probe* out, const char** why) {
    static const char* none = "";
    const char* reason = none;
    landing::Verdict v = landing::Verdict::Unresolved;
    if (!rider || !edge() || !lab_available()) reason = "Refused";
    else if (mode == 0) v = landing::verify(*rider, nullptr, &reason, out);
    else v = landing::lab_self(*rider, mode, &reason);
    if (why) *why = reason ? reason : none;
    return static_cast<uint32_t>(v);
}

void KILN_CALL drill_starve(uint32_t count) {
    if (edge() && lab_available()) landing::set_lab_starve(count);
}

KilnHandle KILN_CALL drill_rider_token(const KilnAttachmentKey* rider) {
    return rider && edge() && lab_available() ? recovery.token_of(of(*rider)) : 0;
}

constexpr RiderRecoveryDrillApi drill{
    {sizeof(RiderRecoveryDrillApi), kRiderRecoveryDrillVersion},
    &drill_start, &drill_exit, &drill_detached, &drill_outcome, &drill_faulted, &drill_reset, &drill_seam, &drill_probe,
    &drill_starve, &drill_rider_token,
};

} // namespace

bool rider_hooks_wanted() { return ride_hooks; }

void rider_recovery_ready() {
    KilnHandle tick = 0, world = 0;
    if (!g_api->subscribe_world || g_api->subscribe_world(g_owner, &world_event, nullptr, &world) != KILN_OK) return;
    if (g_api->subscribe_tick(g_owner, KILN_TICK_PRE, &pre, nullptr, &tick) != KILN_OK) {
        g_api->unsubscribe(world);
        return;
    }
    if (g_api->register_service(g_owner, ks(KILN_ATTACHMENT_SAFETY_SERVICE), &safety) != KILN_OK) {
        g_api->unsubscribe(tick);
        g_api->unsubscribe(world);
        return;
    }
    const bool lab_admission = rider_recovery_lab_admission();
    const bool player_carry = rider_recovery_player_carry();
    // The session row exists before the mods load; a server world decides it in its first Pre.
    report_admission(kNoServerWorld, KILN_CAP_REASON_SESSION);
    if (!frame().present())
        KW_I("rider recovery: mortal carry is held until fall protection and the recovery provider are available");
    if (player_carry)
        KW_I("rider recovery: player carry is on: players are admitted as mortal riders with fall protection and bounded "
             "recovery (kiln.json \"riding\": {\"playerCarry\": false} turns it off); the stock teleport guard installs "
             "in the first server Pre");
    else
        KW_I("rider recovery: player carry is off on this server (kiln.json \"riding\": {\"playerCarry\": false}): no "
             "player is admitted as a mortal rider");
    if (lab_admission)
        KW_W("rider recovery: LAB mortal admission marker present (kiln/data/kiln.world/rider-mortal-admission-lab): "
             "kiln.labbot bots are admitted as lab riders only while kiln.labbot is available (a lab server); never on a "
             "player's server");
    if (drill_switch()) {
        if (g_api->register_service(g_owner, ks(kRiderRecoveryDrillService), &drill) == KILN_OK) {
            drill_registered = true;
            if (lab_admission) {
                // Admission runs on the production identity path: no player-record stand-in for the realm proofs.
                KW_W("rider recovery: LAB drill registered (kiln/data/kiln.world/rider-recovery-drill); never on a player's "
                     "server; rider realm proofs take identity from kiln.attachments.open only (no player-record stand-in)");
            } else {
                rider_realm::set_lab_player(&lab_player);
                KW_W("rider recovery: LAB drill registered (kiln/data/kiln.world/rider-recovery-drill); never on a player's "
                     "server; rider realm proofs check the drill rider's player record while kiln.attachments is held");
            }
        }
    }
}

} // namespace kw
