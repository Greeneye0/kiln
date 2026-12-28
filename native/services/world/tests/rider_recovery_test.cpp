// SPDX-License-Identifier: MIT
#include "../attachment_safety.h"
#include "../attachment_rider.h"
#include "../rider_fall_internal.h"
#include "../rider_landing.h"
#include "../rider_recovery.h"
#include "../rider_recovery_destinations.h"
#include "../rider_recovery_drill.h"
#include "../rider_rock_check.h"
#include "../rider_airborne.h"
#include "../world_internal.h"
#include "../wraps.h"
#include "services/kiln_caps.h"
#include "services/kiln_labbot.h"
#include "services/kiln_players.h"
#include "services/kiln_playerstate.h"
#include "../../../core/src/entity_stamp.h"

#include <cassert>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <map>
#include <string>
#include <string_view>
#include <thread>
#include <unistd.h>
#include <utility>
#include <vector>

// The sources rider_recovery_provider.cpp would report open (its kiln.json setting and lab marker are its own tests).
kw::attachments::RiderAdmission svc_admission{true, false};
bool svc_fall_ready = true, svc_guard_primed = true;
bool svc_riders_expected = false;  // kiln.internal.world.rides: a mod boards riders (the provider's)
bool svc_root_ready = true;        // attachments.cpp: a body can be seated in this server world
const char* svc_lifetime_refusal = nullptr;  // lifetime.cpp: why the entity lifetime ledger is off
bool svc_lifetime_feature = true;            // this build can follow entity lifetimes at all
namespace {
extern bool svc_labbot_present;
extern uint32_t svc_labbot_available;
}  // namespace
namespace kw {
void rider_recovery_ready();
bool rider_hooks_wanted();
namespace rider_fall {
bool bind_rider(KilnHandle h, const rider_identity::AdmittedRider& rider) { return h == 9 && rider.complete(); }
bool ready() { return svc_fall_ready; }
}
namespace rider_realm {
void set_lab_player(bool (*)(const KilnAttachmentKey&)) {}
}
// The game's rock check is its own test (rider_rock_check_test.cpp); here only what the service hands it.
namespace rock_check {
Config svc_config{};
Missing svc_missing = nullptr;
unsigned svc_arms = 0;
void arm(KilnOwner, const Config& config, Missing missing) { svc_config = config, svc_missing = missing, ++svc_arms; }
}  // namespace rock_check
Layout L;
std::atomic<uintptr_t> g_world{0x20000};
void rider_recovery_provider_pre() {}
bool rider_recovery_lab_admission() { return false; }
bool rider_recovery_player_carry() { return svc_admission.players; }
bool rider_recovery_guard_primed() { return svc_guard_primed; }
bool rider_recovery_riders_expected() { return svc_riders_expected; }
bool attachments_root_ready() { return svc_root_ready; }
const char* lifetime_refusal() { return svc_lifetime_refusal; }
// As the provider: the lab source is open only while kiln.labbot is available.
attachments::RiderAdmission rider_recovery_admission() {
    return {svc_admission.lab && svc_labbot_present && svc_labbot_available, svc_admission.players};
}
}  // namespace kw

namespace {

const KilnAttachmentSafetyApi* svc_safety = nullptr;
const RiderRecoveryDrillApi* svc_drill = nullptr;
KilnTickFn svc_pre = nullptr;
void* svc_pre_user = nullptr;
KilnWorldEventFn svc_world_event = nullptr;
void* svc_world_event_user = nullptr;

std::filesystem::path svc_data_dir;
bool svc_labbot_present = false;
bool svc_destination_present = true;
unsigned svc_releases = 0;
uint32_t svc_labbot_available = 0;
uint32_t svc_qualified_calls = 0;
uint64_t svc_world_session = 11;
uint64_t svc_step = 100;
uint32_t svc_clock = 200;
kw::recover::Place svc_place_answer = kw::recover::Place::Pending;
bool svc_standing_here_answer = false;
uint32_t svc_hold_logs = 0;
uint32_t svc_resume_logs = 0;
uint32_t svc_peer = 42;            // the machine the live input session reports
bool svc_players_present = false;  // kiln.players: the roster lists entity 16 (handle 79, joined 5) in game
// The last attachments.player report.
std::string svc_cap_detail = "none";
uint32_t svc_cap_state = 0, svc_cap_reason = 0, svc_cap_reports = 0;
// The attachments.root row, as attachments.cpp reports it.
uint32_t svc_root_state = KILN_CAP_AVAILABLE, svc_root_reason = KILN_CAP_REASON_NONE;
std::string svc_root_text;
bool svc_rock_feature = false;   // this build's signatures found the game's rock check
uint32_t svc_rock_lowered = 0, svc_rock_logs = 0;

KilnResult KILN_CALL fake_labbot_status(KilnLabBotStatus* out) {
    out->available = svc_labbot_available;
    return KILN_OK;
}
uint32_t bot_id = 0;
unsigned svc_places = 0;
const auto player_stamp = kiln::entitystamp::player(79, 5);
const KilnPlayerStateApi svc_input = [] {
    KilnPlayerStateApi t{};
    t.header = {offsetof(KilnPlayerStateApi, gear_visibility), KILN_PLAYERSTATE_VERSION};
    t.input_session = [](KilnEntity e, KilnPlayerInputSession* session) -> KilnResult {
        *session = {svc_world_session, 5, e, 79, svc_peer, 0};
        return KILN_OK;
    };
    return t;
}();
KilnLabBotApi make_labbot_api() {
    KilnLabBotApi t{};
    t.header = {offsetof(KilnLabBotApi, input), KILN_LABBOT_VERSION};
    t.status = &fake_labbot_status;
    t.list = [](KilnLabBotInfo* rows, uint32_t capacity, uint32_t* count) -> KilnResult {
        assert(capacity);
        *count = bot_id ? 1 : 0;
        rows[0].id = bot_id;
        rows[0].entity = 16;
        rows[0].slot = 15;
        rows[0].phase = KILN_LABBOT_IN_GAME;
        rows[0].joined_step = 4;
        rows[0].in_game_step = 6;
        rows[0].player = 79;
        rows[0].machine = 42;
        return KILN_OK;
    };
    return t;
}
const KilnLabBotApi svc_labbot = make_labbot_api();
const KilnPlayersApi svc_players = [] {
    KilnPlayersApi t{};
    t.header = {sizeof(KilnPlayersApi), KILN_PLAYERS_VERSION};
    t.get = [](KilnEntity e, KilnPlayer* out) -> KilnResult {
        if (e != 16) return KILN_ERR_NOT_FOUND;
        out->entity = 16, out->slot = 15, out->state = KILN_PLAYER_IN_GAME, out->flags = KILN_PLAYER_FROM_RECORDS;
        out->handle = 79, out->joined_step = 5;
        return KILN_OK;
    };
    return t;
}();
const KilnCapsApi svc_caps = [] {
    KilnCapsApi t{};
    t.header = {sizeof(KilnCapsApi), KILN_CAPS_VERSION};
    t.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t reason, KilnStr text) -> KilnResult {
        if (std::string_view(name.ptr, name.len) == kw::rock_check::kRow && state == KILN_CAP_UNAVAILABLE) ++svc_rock_lowered;
        if (std::string_view(name.ptr, name.len) != "attachments.player") return KILN_OK;
        svc_cap_state = state, svc_cap_reason = reason, svc_cap_detail.assign(text.ptr ? text.ptr : "", text.len);
        ++svc_cap_reports;
        return KILN_OK;
    };
    t.find = [](KilnStr name, KilnCapRow* row) -> KilnResult {
        if (std::string_view(name.ptr, name.len) != "attachments.root") return KILN_ERR_NOT_FOUND;
        row->state = svc_root_state, row->reason = svc_root_reason, row->text = {svc_root_text.data(), svc_root_text.size()};
        return KILN_OK;
    };
    return t;
}();

bool KILN_CALL fake_dest_seat(const KilnAttachmentRequest*) { return true; }
kw::recover::Live KILN_CALL fake_dest_live(const KilnAttachmentKey*) { return kw::recover::Live::Same; }
bool KILN_CALL fake_dest_qualified(const KilnAttachmentKey*) {
    ++svc_qualified_calls;
    return true;
}
bool KILN_CALL fake_dest_can_place(const KilnAttachmentKey*, kw::recover::Destination, uint32_t) { return false; }
kw::recover::Place KILN_CALL fake_dest_place(const KilnAttachmentKey*, kw::recover::Destination, uint32_t, KilnHandle) {
    ++svc_places;
    return svc_place_answer;
}
bool KILN_CALL fake_dest_settled(const KilnAttachmentKey*) { return false; }
bool KILN_CALL fake_dest_refused(const KilnAttachmentKey*) { return false; }
// What the standing checks and the body look were told about the creature the rider got off.
KilnAttachmentKey svc_left{};
bool svc_left_in_air = false;
uint32_t svc_looks = 0;
kw::recover::Body svc_look_answer = kw::recover::Body::Clear;
bool KILN_CALL fake_dest_standing_here(const KilnAttachmentKey*, const KilnAttachmentKey* left, bool left_in_air) {
    svc_left = left ? *left : KilnAttachmentKey{}, svc_left_in_air = left_in_air;
    return svc_standing_here_answer;
}
void KILN_CALL fake_dest_forget(const KilnAttachmentKey*) {}
bool svc_on_ground_answer = false;
bool KILN_CALL fake_dest_on_ground(const KilnAttachmentKey*, const KilnAttachmentKey*, bool) { return svc_on_ground_answer; }
std::vector<KilnEntity> svc_look_others;
kw::recover::Body KILN_CALL fake_dest_look(const KilnAttachmentKey*, const KilnAttachmentKey* left,
                                           const KilnAttachmentKey* others, uint32_t count) {
    svc_left = *left;
    svc_look_others.clear();
    for (uint32_t i = 0; i < count; ++i) svc_look_others.push_back(others[i].entity);
    ++svc_looks;
    return svc_look_answer;
}

const RiderRecoveryDestinationsApi svc_dest{
    {sizeof(RiderRecoveryDestinationsApi), kRiderRecoveryDestinationsVersion},
    &fake_dest_seat, &fake_dest_live, &fake_dest_qualified, &fake_dest_can_place, &fake_dest_place, &fake_dest_settled,
    &fake_dest_refused, &fake_dest_standing_here, &fake_dest_forget, &fake_dest_on_ground, &fake_dest_look,
};

KilnResult KILN_CALL fake_fall_begin(uint64_t, KilnEntity, uint32_t, uint64_t, KilnHandle* out) {
    *out = 9;
    return KILN_OK;
}
bool svc_fall_valid = true;  // false: fall protection lost (a recovery fault)
bool KILN_CALL fake_fall_valid(KilnHandle h) { return h == 9 && svc_fall_valid; }
KilnResult KILN_CALL fake_fall_release(KilnHandle) { ++svc_releases; return KILN_OK; }
bool KILN_CALL fake_fall_suppress(KilnEntity, uintptr_t, const float*, uint64_t) { return false; }
bool KILN_CALL fake_fall_armed() { return false; }
std::vector<bool> svc_falling;  // set_falling calls, in order
bool KILN_CALL fake_fall_set_falling(KilnHandle h, bool on) {
    svc_falling.push_back(on);
    return h == 9;
}

const KilnRiderFallApi svc_fall{
    {sizeof(KilnRiderFallApi), KILN_RIDER_FALL_VERSION},
    &fake_fall_begin, &fake_fall_valid, &fake_fall_release, &fake_fall_suppress, &fake_fall_armed, &fake_fall_set_falling,
};

bool svc_on_tick = true;
bool KILN_CALL fake_on_tick() { return svc_on_tick; }
KilnResult KILN_CALL fake_tick_info(KilnTickInfo* out) {
    out->world_kind = KILN_WORLD_SERVER;
    out->step = svc_step;
    out->clock = svc_clock;
    return KILN_OK;
}
const void* KILN_CALL fake_service(KilnStr name, uint32_t) {
    const std::string_view id(name.ptr, name.len);
    if (id == KILN_PLAYERSTATE_SERVICE) return &svc_input;
    if (id == KILN_LABBOT_SERVICE) return svc_labbot_present ? &svc_labbot : nullptr;
    if (id == kRiderRecoveryDestinationsService) return svc_destination_present ? &svc_dest : nullptr;
    if (id == KILN_RIDER_FALL_SERVICE) return &svc_fall;
    if (id == KILN_PLAYERS_SERVICE) return svc_players_present ? &svc_players : nullptr;
    if (id == KILN_CAPS_SERVICE) return &svc_caps;
    return nullptr;
}
KilnResult KILN_CALL fake_register_service(KilnOwner, KilnStr name, const void* table) {
    const std::string_view id(name.ptr, name.len);
    if (id == KILN_ATTACHMENT_SAFETY_SERVICE) svc_safety = static_cast<const KilnAttachmentSafetyApi*>(table);
    if (id == kRiderRecoveryDrillService) svc_drill = static_cast<const RiderRecoveryDrillApi*>(table);
    return KILN_OK;
}
KilnResult KILN_CALL fake_subscribe_tick(KilnOwner, int32_t phase, KilnTickFn fn, void* user, KilnHandle* out) {
    if (phase == KILN_TICK_PRE) svc_pre = fn, svc_pre_user = user;
    *out = 1;
    return KILN_OK;
}
KilnResult KILN_CALL fake_subscribe_world(KilnOwner, KilnWorldEventFn fn, void* user, KilnHandle* out) {
    svc_world_event = fn, svc_world_event_user = user;
    *out = 2;
    return KILN_OK;
}
KilnResult KILN_CALL fake_path(int32_t kind, char* buffer, size_t capacity, size_t* out_len) {
    const std::string text = svc_data_dir.string();
    if (kind != KILN_PATH_DATA || text.size() > capacity) return KILN_ERR_UNAVAILABLE;
    std::memcpy(buffer, text.data(), text.size());
    *out_len = text.size();
    return KILN_OK;
}
uintptr_t KILN_CALL fake_world(uint32_t) { return 0x20000; }

KilnApi make_svc_api() {
    KilnApi a{};
    a.size = sizeof a;
    a.on_tick_thread = &fake_on_tick;
    a.tick_info = &fake_tick_info;
    a.service = &fake_service;
    a.register_service = &fake_register_service;
    a.subscribe_tick = &fake_subscribe_tick;
    a.subscribe_world = &fake_subscribe_world;
    a.path = &fake_path;
    a.world = &fake_world;
    a.feature = [](KilnStr name) -> bool {
        if (std::string_view(name.ptr, name.len) == "qualified/world.entity_incarnation") return svc_lifetime_feature;
        return svc_rock_feature && std::string_view(name.ptr, name.len) == kw::rock_check::kRow;
    };
    return a;
}
const KilnApi svc_api = make_svc_api();

}  // namespace

namespace kw {
const KilnApi* g_api = &svc_api;
KilnOwner g_owner = 7;
void logf(int, const char* fmt, ...) {
    if (!fmt) return;
    const std::string_view sv(fmt);
    if (sv == "%s") ++svc_rock_logs;
    if (sv.find("new rides are held until every rider is off") != std::string_view::npos) ++svc_hold_logs;
    if (sv.find("new rides re-open") != std::string_view::npos) ++svc_resume_logs;
}
uint64_t KILN_CALL game_world_session(uint32_t kind) { return kind == KILN_WORLD_SERVER ? svc_world_session : 0; }
uint32_t KILN_CALL in_program() { return 0; }
KilnResult KILN_CALL t_entity_open(KilnOwner, uint64_t, uint32_t, uint64_t, KilnEntity, KilnObjectRef*) {
    return KILN_ERR_UNAVAILABLE;
}
// rider_airborne.cpp asks only when its book is full.
KilnResult core_entity_open(uint64_t, KilnEntity, KilnObjectRef*) { return KILN_ERR_UNAVAILABLE; }
namespace landing {
void set_lab_seam(SeamFn, void*) {}
void set_lab_starve(uint32_t) {}
Verdict verify(const KilnAttachmentKey&, const Candidate*, const char** why, Probe*, const Left&) {
    if (why) *why = "";
    return Verdict::Unresolved;
}
Verdict lab_self(const KilnAttachmentKey&, uint32_t, const char** why) {
    if (why) *why = "";
    return Verdict::Unresolved;
}
}  // namespace landing
}  // namespace kw

static void drill_service_guards() {
    svc_data_dir = std::filesystem::temp_directory_path() / ("kiln-rider-recovery-drill-" + std::to_string(::getpid()));
    std::error_code ec;
    std::filesystem::create_directories(svc_data_dir / "kiln.world", ec);
    std::ofstream(svc_data_dir / "kiln.world" / "rider-recovery-drill").put('\n');

    svc_labbot_present = false;
    svc_labbot_available = 0;
    svc_qualified_calls = 0;
    kw::rider_recovery_ready();
    assert(svc_safety && svc_drill && svc_pre && svc_world_event);
    // attachments.player is a session row: pending from the start, before any mod loads.
    assert(svc_cap_reports == 1 && svc_cap_state == KILN_CAP_PENDING && svc_cap_reason == KILN_CAP_REASON_SESSION);

    KilnTickInfo tick{};
    tick.size = sizeof tick;
    tick.world_kind = KILN_WORLD_SERVER;
    tick.step = svc_step;
    tick.clock = svc_clock;

    // Without kiln.labbot available, Pre must never call qualified() (which installs the stock teleport REPLACE wrap).
    svc_pre(&tick, svc_pre_user);
    assert(svc_qualified_calls == 0);

    svc_labbot_present = true;
    svc_labbot_available = 0;
    svc_pre(&tick, svc_pre_user);
    assert(svc_qualified_calls == 0);

    // Once kiln.labbot is available, Pre primes the stock teleport guard once, then stops asking.
    svc_labbot_available = 1;
    svc_pre(&tick, svc_pre_user);
    assert(svc_qualified_calls == 1);
    svc_pre(&tick, svc_pre_user);
    assert(svc_qualified_calls == 1);

    // rider_token() matches the exact rider key (entity, generation, world, player_session), never a stale or
    // replacement player sharing the same entity slot.
    const KilnAttachmentKey active{16, 3, 11, player_stamp};
    KilnAttachmentRequest req{};
    req.size = sizeof req;
    req.child = active;
    req.target = KILN_ATTACH_TARGET_POINT;
    req.point = 3;
    req.parent = {8000, 1, active.world, 0};
    KilnHandle token = 0;
    assert(svc_drill->start(&active, 0, &token) == KILN_ERR_UNAVAILABLE && !token); // no matching bot roster
    bot_id = 1;
    assert(svc_safety->begin(7, 1, &req, &token) == KILN_OK && token != 0);
    assert(svc_drill->rider_token(&active) == token);
    auto updated = req;
    updated.offset.position[1] = 2.5f;
    assert(svc_safety->update(token, &updated));
    ++updated.point;
    assert(!svc_safety->update(token, &updated));
    updated = req;
    ++updated.parent.generation;
    assert(!svc_safety->update(token, &updated));
    updated = req;
    updated.target = KILN_ATTACH_TARGET_ROOT;
    updated.point = 0;
    updated.flags = KILN_ATTACH_INHERIT_SCALE;
    assert(!svc_safety->update(token, &updated));
    assert(svc_safety->valid(token));

    auto wrong_gen = active;
    wrong_gen.generation = 4;
    assert(svc_drill->rider_token(&wrong_gen) == 0);

    auto wrong_session = active;
    wrong_session.player_session = 999;
    assert(svc_drill->rider_token(&wrong_session) == 0);

    auto wrong_world = active;
    wrong_world.world = 12;
    assert(svc_drill->rider_token(&wrong_world) == 0);

    // When the server world stops, drill_primed resets so the next server world installs its own stock teleport guard.
    KilnWorldEvent ev{};
    ev.size = sizeof ev;
    ev.kind = KILN_WORLD_SERVER;
    ev.event = KILN_WORLD_STOPPING;
    svc_world_event(&ev, svc_world_event_user);
    assert(svc_drill->rider_token(&active) == 0);

    const uint32_t before_restart = svc_qualified_calls;
    ++svc_world_session;
    ++tick.step;
    svc_pre(&tick, svc_pre_user);
    assert(svc_qualified_calls == before_restart + 1);

    // A forced exit with no spot found (every route refused, the rider not standing yet): the rider is released where it
    // is with fall protection for the drop, nothing is sealed or logged as held, and the same player may board again
    // at once. A recovery fault (fall protection lost) holds new rides and says so once; as soon as every rider is off,
    // riding re-opens by itself (logged once), with no restart.
    {
        svc_hold_logs = 0;
        svc_resume_logs = 0;
        svc_place_answer = kw::recover::Place::Refused;
        svc_standing_here_answer = false;
        const KilnAttachmentKey rider_key{16, 3, svc_world_session, player_stamp};
        KilnAttachmentRequest r{};
        r.size = sizeof r;
        r.child = rider_key;
        auto step = [&] {
            ++tick.step;
            tick.clock += 2;
            svc_clock = tick.clock;
            svc_pre(&tick, svc_pre_user);
        };
        KilnHandle tok = 0;
        assert(svc_safety->begin(7, 10, &r, &tok) == KILN_OK && tok != 0);
        assert(svc_safety->prepare_end(tok, KILN_ATTACH_FORCED) == KILN_OK);
        svc_safety->complete_end(tok, KILN_ATTACH_FORCED);
        const auto before = svc_releases;
        for (int i = 0; i < 10; ++i) step();
        assert(!svc_drill->faulted() && svc_hold_logs == 0 && svc_resume_logs == 0);
        assert(svc_drill->rider_token(&r.child) == tok && svc_releases == before);  // landing, still protected
        KilnHandle again = 0;
        assert(svc_safety->begin(7, 11, &r, &again) == KILN_OK && again != 0 && again != tok);
        assert(svc_drill->outcome(tok, nullptr) == static_cast<uint32_t>(kw::recover::Outcome::Released) &&
               svc_releases == before);  // the new ride took over the hold
        // Nobody boarding again: the landing window ends the release and protection goes, still nothing held.
        assert(svc_safety->prepare_end(again, KILN_ATTACH_FORCED) == KILN_OK);
        svc_safety->complete_end(again, KILN_ATTACH_FORCED);
        for (uint32_t i = 0; i < kw::recover::LandingClocks / 2 + 2; ++i) step();
        assert(svc_drill->outcome(again, nullptr) == static_cast<uint32_t>(kw::recover::Outcome::Released));
        assert(!svc_drill->faulted() && svc_drill->rider_token(&r.child) == 0 && svc_releases == before + 1);

        // The recovery provider goes missing while the player rides: a recovery fault. Carry authority is revoked and
        // new rides are held, logged once.
        KilnHandle riding = 0;
        assert(svc_safety->begin(7, 12, &r, &riding) == KILN_OK && riding);
        svc_destination_present = false;
        step();
        step();
        assert(svc_drill->faulted() && svc_hold_logs == 1 && svc_resume_logs == 0 && !svc_safety->valid(riding));
        // A prolonged outage must not freeze fall protection or defer the exit. As soon as
        // removal is confirmed the latch opens, even though the rider is still landing.
        assert(svc_safety->prepare_end(riding, KILN_ATTACH_VOLUNTARY) == KILN_OK);
        svc_safety->complete_end(riding, KILN_ATTACH_VOLUNTARY);
        step();
        assert(svc_drill->rider_token(&r.child) == riding && !svc_drill->faulted());
        assert(svc_cap_reason == KILN_CAP_REASON_SERVICE_MISSING);
        KilnHandle blocked = 0;
        assert(svc_safety->begin(7, 13, &r, &blocked) == KILN_ERR_UNAVAILABLE && blocked == 0);
        for (uint32_t i = 0; i < kw::recover::LandingClocks / 2 + 2; ++i) step();
        assert(svc_drill->outcome(riding, nullptr) == static_cast<uint32_t>(kw::recover::Outcome::Released));
        assert(svc_releases == before + 2 && svc_hold_logs == 1 && svc_resume_logs == 1);
        svc_destination_present = true;
        step();
        KilnHandle remount = 0;
        assert(svc_safety->begin(7, 14, &r, &remount) == KILN_OK && remount != 0);
        step();
        assert(svc_hold_logs == 1 && svc_resume_logs == 1);
        // Fall protection lost during a forced exit is a recovery fault too; alone on the server, the rider is off at
        // once (released) and riding re-opens in the same step.
        assert(svc_safety->prepare_end(remount, KILN_ATTACH_FORCED) == KILN_OK);
        svc_safety->complete_end(remount, KILN_ATTACH_FORCED);
        svc_fall_valid = false;
        step();
        svc_fall_valid = true;
        assert(svc_drill->outcome(remount, nullptr) == static_cast<uint32_t>(kw::recover::Outcome::Released));
        assert(!svc_drill->faulted() && svc_hold_logs == 2 && svc_resume_logs == 2);
        svc_world_event(&ev, svc_world_event_user);
        svc_place_answer = kw::recover::Place::Pending;
        svc_standing_here_answer = false;
    }

    // Target loss (PARENT_DIED / PARENT_GONE) keeps the living rider on forced recovery until standing;
    // terminal rider/world loss (CHILD_DIED / CHILD_GONE / DISCONNECTED / WORLD_ENDED) in prepare_end closes
    // immediately so an immediate same-session respawn never inherits protection or recovery moves.
    {
        svc_place_answer = kw::recover::Place::Pending;
        svc_standing_here_answer = false;
        const KilnAttachmentKey rider_key{16, 3, svc_world_session, player_stamp};
        KilnAttachmentRequest r{};
        r.size = sizeof r;
        r.child = rider_key;

        for (uint32_t target_loss : {KILN_ATTACH_PARENT_DIED, KILN_ATTACH_PARENT_GONE}) {
            KilnHandle tok = 0;
            assert(svc_safety->begin(7, 20 + target_loss, &r, &tok) == KILN_OK && tok != 0);
            assert(svc_safety->prepare_end(tok, target_loss) == KILN_OK);
            assert(!svc_safety->valid(tok));
            assert(svc_drill->rider_token(&r.child) == tok);
            assert(svc_drill->outcome(tok, nullptr) == static_cast<uint32_t>(kw::recover::Outcome::None));
            svc_world_event(&ev, svc_world_event_user);
            ++svc_world_session;
            r.child.world = svc_world_session;
        }

        for (uint32_t terminal_reason : {KILN_ATTACH_CHILD_DIED, KILN_ATTACH_CHILD_GONE, KILN_ATTACH_DISCONNECTED,
                                         KILN_ATTACH_WORLD_ENDED}) {
            KilnHandle tok = 0;
            assert(svc_safety->begin(7, 40 + terminal_reason, &r, &tok) == KILN_OK && tok != 0);
            assert(svc_safety->prepare_end(tok, terminal_reason) == KILN_OK);
            assert(!svc_safety->valid(tok));
            assert(svc_drill->rider_token(&r.child) == 0);
            assert(svc_drill->outcome(tok, nullptr) == static_cast<uint32_t>(kw::recover::Outcome::Ended));
            assert(!svc_drill->faulted());
            // Late detached confirmation after terminal close is a safe no-op and does not disturb a successor.
            svc_safety->complete_end(tok, terminal_reason);
            KilnHandle next_life = 0;
            assert(svc_safety->begin(7, 60 + terminal_reason, &r, &next_life) == KILN_OK && next_life != 0 &&
                   next_life != tok);
            assert(svc_safety->valid(next_life));
            svc_world_event(&ev, svc_world_event_user);
            ++svc_world_session;
            r.child.world = svc_world_session;
        }
    }

    // A forced recovery outlives the attachment row. A replacement bot with the very same player stamp
    // must receive neither the old guard nor a placement after the row has gone.
    req.child.world = svc_world_session;
    assert(svc_safety->begin(7, 98, &req, &token) == KILN_OK);
    assert(svc_safety->prepare_end(token, KILN_ATTACH_PARENT_GONE) == KILN_OK);
    svc_safety->complete_end(token, KILN_ATTACH_PARENT_GONE);
    const auto before_places = svc_places;
    const auto before_release = svc_releases;
    ++bot_id;
    ++tick.step;
    svc_pre(&tick, svc_pre_user);
    assert(svc_places == before_places && svc_releases == before_release + 1);
    assert(svc_drill->outcome(token, nullptr) == static_cast<uint32_t>(kw::recover::Outcome::Ended));
    assert(!svc_drill->faulted());
    for (bool off_thread : {true, false}) {
        svc_on_tick = !off_thread;
        svc_labbot_available = off_thread;
        uint32_t refused_moves = 99;
        assert(svc_drill->outcome(token, &refused_moves) == static_cast<uint32_t>(kw::recover::Outcome::None) && !refused_moves);
        assert(svc_drill->faulted());
    }
    svc_labbot_available = 1;
    assert(!svc_drill->faulted());

    // A terminal reason cannot turn into a forced move if a missing provider returns after respawn.
    req.child.world = svc_world_session;
    assert(svc_safety->begin(7, 99, &req, &token) == KILN_OK);
    const auto before = svc_releases;
    svc_destination_present = false;
    assert(svc_safety->prepare_end(token, KILN_ATTACH_CHILD_DIED) == KILN_OK);
    svc_safety->complete_end(token, KILN_ATTACH_CHILD_DIED);
    assert(svc_releases == before + 1);
    svc_destination_present = true;
    svc_place_answer = kw::recover::Place::Accepted;
    svc_pre(&tick, svc_pre_user);
    uint32_t moves = 99;
    assert(svc_drill->outcome(token, &moves) == static_cast<uint32_t>(kw::recover::Outcome::Ended) && !moves);
    assert(!svc_drill->rider_token(&req.child) && svc_releases == before + 1);
    std::filesystem::remove_all(svc_data_dir, ec);
    std::cout << "rider recovery drill guards: PASS\n";
}

// A real player through the production safety service: admitted by the player source (no kiln.labbot at all) and bound
// to the game's record. A machine swap under the same stamp ends the recovery at once (protection released); a roster
// outage revokes carry authority without ending or moving anything; player carry off admits nobody; attachments.player
// says why each time.
static void player_service_path() {
    KilnWorldEvent stop{};
    stop.size = sizeof stop;
    stop.kind = KILN_WORLD_SERVER;
    stop.event = KILN_WORLD_STOPPING;
    svc_world_event(&stop, svc_world_event_user);
    assert(svc_cap_state == KILN_CAP_PENDING && svc_cap_reason == KILN_CAP_REASON_SESSION);
    ++svc_world_session;
    // Clear any seal a drill fixture left, as a lab would before the next drill.
    svc_labbot_present = true;
    svc_labbot_available = 1;
    assert(svc_drill->reset() == KILN_OK && !svc_drill->faulted());
    svc_labbot_present = false;
    svc_labbot_available = 0;
    svc_players_present = true;
    svc_admission = {false, true};
    svc_place_answer = kw::recover::Place::Pending;
    svc_standing_here_answer = false;
    KilnTickInfo tick{};
    tick.size = sizeof tick;
    tick.world_kind = KILN_WORLD_SERVER;
    tick.step = svc_step;
    tick.clock = svc_clock;
    auto pre = [&] {
        ++tick.step;
        tick.clock += 2;
        svc_clock = tick.clock;
        svc_pre(&tick, svc_pre_user);
    };
    pre();
    assert(svc_cap_state == KILN_CAP_AVAILABLE && svc_cap_reason == KILN_CAP_REASON_NONE);
    // With no mod that boards riders nothing is hooked before somebody boards.
    const auto unasked = kw::rock_check::svc_arms;
    pre();
    assert(kw::rock_check::svc_arms == unasked);
    // A mod boards riders: the rock check is hooked as soon as a rider could be admitted, before anyone boards, and once.
    svc_riders_expected = true;
    svc_fall_ready = false;
    pre();
    assert(kw::rock_check::svc_arms == unasked && !kw::rider_hooks_wanted());
    svc_fall_ready = true;
    // Without attachments.root nobody can be seated in this world: its hooks stay out.
    svc_root_ready = false;
    pre();
    assert(kw::rock_check::svc_arms == unasked && !kw::rider_hooks_wanted());
    svc_root_ready = true;
    pre();
    assert(kw::rock_check::svc_arms == unasked + 1 && kw::rider_hooks_wanted());  // attachments.cpp, rider_focus.cpp
    pre();
    assert(kw::rock_check::svc_arms == unasked + 1);
    svc_riders_expected = false;

    const KilnAttachmentKey player{16, 3, svc_world_session, player_stamp};
    KilnAttachmentRequest r{};
    r.size = sizeof r;
    r.child = player;
    r.target = KILN_ATTACH_TARGET_ROOT;
    r.flags = KILN_ATTACH_INHERIT_SCALE;
    r.parent = {8000, 1, player.world, 0};
    KilnHandle tok = 0;
    // Boarding arms the hook on the game's rock check, with this rider in care from then on.
    const auto armed = kw::rock_check::svc_arms;
    assert(svc_safety->begin(7, 200, &r, &tok) == KILN_OK && tok && svc_safety->valid(tok));
    const auto& rock = kw::rock_check::svc_config;
    assert(kw::rock_check::svc_arms == armed + 1 && rock.server_world == &kw::g_world && rock.in_care(16) && !rock.in_care(17));
    pre();
    assert(svc_safety->valid(tok) && rock.in_care(16));
    // The hook that stays out is one line; its row is lowered only when it says the check was found.
    kw::rock_check::svc_missing("no rock check");
    assert(svc_rock_logs == 1 && svc_rock_lowered == 0);
    svc_rock_feature = true;
    kw::rock_check::svc_missing("no rock check");
    assert(svc_rock_logs == 2 && svc_rock_lowered == 1);
    // Another machine in the slot under the same record and stamp: Replaced, ended, protection released at once.
    const auto before = svc_releases;
    svc_peer = 43;
    pre();
    assert(!svc_safety->valid(tok) && svc_releases == before + 1);
    svc_safety->complete_end(tok, KILN_ATTACH_CHILD_GONE);
    svc_peer = 42;
    // The same player boards again: a fresh admission binds the current record.
    KilnHandle again = 0;
    assert(svc_safety->begin(7, 202, &r, &again) == KILN_OK && again && again != tok && svc_safety->valid(again));
    // A roster outage is not a disconnect: carry authority is revoked, nothing ends, nothing is released.
    svc_players_present = false;
    const auto during = svc_releases;
    pre();
    assert(!svc_safety->valid(again) && svc_releases == during);
    svc_players_present = true;
    // The disconnect itself is terminal: ended and released, the next session inherits nothing.
    assert(svc_safety->prepare_end(again, KILN_ATTACH_DISCONNECTED) == KILN_OK && svc_releases == during + 1);
    svc_safety->complete_end(again, KILN_ATTACH_DISCONNECTED);
    pre();
    assert(svc_cap_state == KILN_CAP_AVAILABLE);
    // Getting off: the player's voluntary end needs no checked ground (this provider's look ahead answers no), nothing
    // is moved, carry stays available for everyone, and protection goes once the landing window has passed.
    KilnHandle off_mount = 0;
    assert(svc_safety->begin(7, 205, &r, &off_mount) == KILN_OK && off_mount);
    const auto riding = svc_releases;
    assert(svc_safety->prepare_end(off_mount, KILN_ATTACH_VOLUNTARY) == KILN_OK && !svc_safety->valid(off_mount));
    svc_safety->complete_end(off_mount, KILN_ATTACH_VOLUNTARY);
    for (uint32_t i = 0; i < kw::recover::LandingClocks / 2 + 1; ++i) pre();
    assert(svc_releases == riding + 1 && svc_cap_state == KILN_CAP_AVAILABLE);
    // In the air: a forced end goes to a protected fall with no placement, and the private safety table takes a chosen
    // exit. The creature is in the air because kiln.internal.world.airborne was told so.
    {
        const auto placed = svc_places;
        KilnHandle flying = 0;
        assert(kw::airborne::set(8000, 1, 1) == KILN_OK);
        r.target = KILN_ATTACH_TARGET_ROOT;
        r.parent = {8000, 1, player.world, 0};
        assert(svc_safety->begin(7, 206, &r, &flying) == KILN_OK && flying);
        svc_falling.clear();
        svc_looks = 0;
        assert(svc_safety->prepare_end(flying, KILN_ATTACH_PARENT_DIED) == KILN_OK);
        svc_safety->complete_end(flying, KILN_ATTACH_PARENT_DIED);
        assert(svc_falling.empty());
        pre();
        assert(svc_looks == 1 && svc_falling == std::vector<bool>{true} && svc_places == placed);
        assert(svc_left.entity == 8000 && svc_left.generation == 1 && svc_look_others.empty());
        pre();
        assert(svc_left_in_air);
        const auto flown = svc_releases;
        for (uint32_t i = 0; i < kw::recover::FallClocks / 2 + 1; ++i) pre();
        assert(svc_releases == flown + 1);  // the longest hold frees the slot
        assert(kw::airborne::set(8000, 1, 0) == KILN_OK);
        // SafeFall and LetGo through the safety table: the first frees the velocity, the second drops the hold.
        assert(svc_safety->prepare_exit);
        // A teleport off a creature on the ground comes to the same as SafeFall here, and nothing is placed.
        for (uint32_t exit : {uint32_t{KILN_ATTACH_EXIT_SAFE_FALL}, uint32_t{KILN_ATTACH_EXIT_LET_GO}, KILN_ATTACH_EXIT_TELEPORTED}) {
            KilnHandle chosen = 0;
            assert(svc_safety->begin(7, 209 + exit, &r, &chosen) == KILN_OK && chosen);
            svc_falling.clear();
            const auto released = svc_releases;
            assert(svc_safety->prepare_exit(chosen, exit) == KILN_OK && !svc_safety->valid(chosen));
            svc_safety->complete_end(chosen, KILN_ATTACH_VOLUNTARY);
            if (exit == KILN_ATTACH_EXIT_LET_GO) assert(svc_falling.empty() && svc_releases == released + 1);
            else assert(svc_falling == std::vector<bool>{true} && svc_releases == released);
            for (uint32_t i = 0; i < kw::recover::FallClocks / 2 + 1; ++i) pre();
            assert(svc_releases == released + 1);  // one hold, released once
            assert(svc_places == placed);
        }
        KilnHandle refused = 0;
        assert(svc_safety->begin(7, 212, &r, &refused) == KILN_OK && refused);
        assert(svc_safety->prepare_exit(refused, 3) == KILN_ERR_INVALID_ARGUMENT && svc_safety->valid(refused));
        assert(svc_safety->prepare_end(refused, KILN_ATTACH_DISCONNECTED) == KILN_OK);
        svc_safety->complete_end(refused, KILN_ATTACH_DISCONNECTED);
    }
    // The world stops while a rider is getting off: the removal it confirms touches no game memory any more.
    {
        KilnHandle last = 0;
        assert(svc_safety->begin(7, 220, &r, &last) == KILN_OK && last);
        svc_falling.clear();
        assert(svc_safety->prepare_end(last, KILN_ATTACH_VOLUNTARY) == KILN_OK);
        svc_safety->complete_end(last, KILN_ATTACH_WORLD_ENDED);
        assert(svc_falling.empty());
        const auto released = svc_releases;
        for (uint32_t i = 0; i < kw::recover::LandingClocks / 2 + 1; ++i) pre();
        assert(svc_releases == released + 1);
    }
    // Player carry off: nobody is admitted, and the row names the setting.
    svc_admission = {false, false};
    KilnHandle off = 0;
    assert(svc_safety->begin(7, 203, &r, &off) == KILN_ERR_UNAVAILABLE && !off);
    pre();
    assert(svc_cap_state == KILN_CAP_UNAVAILABLE && svc_cap_reason == KILN_CAP_REASON_POLICY &&
           svc_cap_detail.find("playerCarry") != std::string::npos);
    // A marked lab with player carry off: a real player (no bot in the roster) is still refused.
    svc_admission = {true, false};
    svc_labbot_present = true;
    svc_labbot_available = 1;
    const auto saved_bot = bot_id;
    bot_id = 0;
    assert(svc_safety->begin(7, 204, &r, &off) == KILN_ERR_UNAVAILABLE && !off);
    bot_id = saved_bot;
    svc_labbot_present = false;
    svc_labbot_available = 0;
    // The row follows the safety frame: fall protection, the teleport guard, the seal.
    svc_admission = {false, true};
    svc_fall_ready = false;
    pre();
    assert(svc_cap_state == KILN_CAP_UNAVAILABLE && svc_cap_reason == KILN_CAP_REASON_SYMBOL_MISSING);
    svc_fall_ready = true;
    svc_guard_primed = false;
    pre();
    assert(svc_cap_state == KILN_CAP_PENDING && svc_cap_reason == KILN_CAP_REASON_SESSION);
    svc_guard_primed = true;
    pre();
    assert(svc_cap_state == KILN_CAP_AVAILABLE);
    // The entity lifetime observers failed at the start while the guard is ready: nobody can be seated until the next one.
    const auto says = [](const char* what) { return svc_cap_detail.find(what) != std::string::npos; };
    svc_lifetime_refusal = "the observers could not all be installed";
    svc_root_ready = false;
    svc_root_state = KILN_CAP_UNAVAILABLE, svc_root_reason = KILN_CAP_REASON_POLICY, svc_root_text = svc_lifetime_refusal;
    pre();
    assert(svc_cap_state == KILN_CAP_UNAVAILABLE && svc_cap_reason == KILN_CAP_REASON_FAULTED);
    assert(says("the observers could not all be installed") && says("until the next start"));
    svc_guard_primed = false;  // and the guard that is still going in doesn't hide it
    pre();
    assert(svc_cap_state == KILN_CAP_UNAVAILABLE && svc_cap_reason == KILN_CAP_REASON_FAULTED);
    svc_guard_primed = true;
    // A game build Kiln can't follow entities on at all: no start brings it back.
    svc_lifetime_feature = false;
    pre();
    assert(svc_cap_state == KILN_CAP_UNAVAILABLE && svc_cap_reason == KILN_CAP_REASON_POLICY && !says("until the next start"));
    svc_lifetime_feature = true;
    svc_lifetime_refusal = nullptr;
    // A world that starts: attachments.root is decided a moment later in the same step.
    svc_root_state = KILN_CAP_PENDING, svc_root_reason = KILN_CAP_REASON_SESSION, svc_root_text = "waiting for the server world";
    pre();
    assert(svc_cap_state == KILN_CAP_PENDING && svc_cap_reason == KILN_CAP_REASON_SESSION);
    // A world that can't seat a body: with the row's own reason.
    svc_root_state = KILN_CAP_UNAVAILABLE, svc_root_reason = KILN_CAP_REASON_FAULTED, svc_root_text = "the program is unavailable";
    pre();
    assert(svc_cap_state == KILN_CAP_UNAVAILABLE && svc_cap_reason == KILN_CAP_REASON_FAULTED && says("the program is unavailable"));
    const auto refused_reports = svc_cap_reports;
    pre();
    assert(svc_cap_reports == refused_reports);
    svc_root_state = KILN_CAP_AVAILABLE, svc_root_reason = KILN_CAP_REASON_NONE, svc_root_text.clear();
    svc_root_ready = true;
    pre();
    assert(svc_cap_state == KILN_CAP_AVAILABLE && svc_cap_reason == KILN_CAP_REASON_NONE);
    // A report goes out on change only.
    const auto reports = svc_cap_reports;
    pre();
    pre();
    assert(svc_cap_reports == reports);
    svc_world_event(&stop, svc_world_event_user);
    ++svc_world_session;
    svc_admission = {true, false};
    svc_players_present = false;
    std::cout << "rider recovery player service path: PASS\n";
}

using namespace kw::recover;

struct Game {
    Live state = Live::Same;
    bool qualification = true;
    bool qualified_alternate = true;
    bool protection_ok = true;
    // Per-route place() answers. Accepted counts a displacement.
    Place nearby = Place::Accepted, escape = Place::Accepted, engine = Place::Accepted;
    bool landed = false;   // settled(): verified standing at the last accepted destination
    bool refused = false;  // placement_refused(): the last accepted move failed its native verification
    bool here = false;     // standing_here(): verified standing where the rider is now
    // The provider holds a same-destination resubmission (a transient final-revalidation refusal) or a move still in
    // flight: its standing_here() answers false until it drops them, and a move in flight could still land.
    bool placing = false;
    int releases = 0, here_calls = 0, abandoned = 0;
    std::vector<Destination> moves;

    bool qualified(const Key&) const { return qualification && qualified_alternate; }
    bool admits = true;  // live() binds an identity source for an unbound rider
    KilnHandle acquire(const Key&, const kw::rider_identity::AdmittedRider& r) const {
        return protection_ok && r.bound() ? 9 : 0;
    }
    bool protected_now(KilnHandle token) const { return token == 9 && protection_ok; }
    Live live(const Key&, kw::rider_identity::AdmittedRider& r) const {
        if (state == Live::Same && admits && !r.bound()) r = {0, 64, 7, 12, 0, 0, kw::rider_identity::RiderSource::player};
        return state;
    }
    Place answer(Destination route) const {
        return route == Destination::Nearby ? nearby : route == Destination::Escape ? escape : engine;
    }
    Place place(const Key&, Destination route, uint32_t, KilnHandle protection) {
        assert(protection == 9);
        const auto result = answer(route);
        if (result == Place::Accepted) {
            moves.push_back(route);
            refused = landed = false;
        }
        return result;
    }
    bool settled(const Key&) const { return landed; }
    bool placement_refused(const Key&) const { return refused; }
    Key last_left{};
    bool last_left_air = false;
    bool standing_here(const Key&, const Key& left, bool left_air) {
        ++here_calls;
        last_left = left, last_left_air = left_air;
        return here && !placing;
    }
    bool ground = false;  // on_ground(): the game's own Grounded flag for the rider now
    bool on_ground(const Key&, const Key&, bool) const { return ground; }
    bool air = false;  // in_air(): the flight controller's last word about the creature the rider sits on
    bool in_air(const Key&) const { return air; }
    Body look_answer = Body::Clear;  // look(): the one look at the rider's own body box
    int looks = 0;
    std::vector<Key> look_others;  // who else left the same creature, as the last look was told
    Body look(const Key&, const Key& left, const Key* others, uint32_t count) {
        ++looks;
        last_left = left;
        look_others.assign(others, others + count);
        return look_answer;
    }
    std::vector<bool> falls;  // set_falling calls: true = the velocity is the game's from now on
    void set_falling(KilnHandle token, bool on) { assert(token == 9); falls.push_back(on); }
    // The core stopped placing this rider (released where it is): the provider drops its search and resubmission and
    // refuses any move still in flight.
    void abandon(const Key& key) { assert(key == rider_key); ++abandoned; placing = false; }
    // Every finish drops the provider's per-rider state before the protection goes.
    void release(KilnHandle token) { assert(token == 9); ++releases; assert(forgotten >= releases); }
    void forget(const Key& key) { assert(key == rider_key); ++forgotten; }
    Key rider_key{1, 3, 11, 12};
    int forgotten = 0;
};

static constexpr Key rider{1, 3, 11, 12};

static KilnHandle forced(Recovery& service, Game& game, uint32_t clock, Seat seat = {}) {
    const auto token = service.begin(rider, 1, game, seat);
    assert(token);
    assert(service.prepare(token, true, clock, game));
    service.detached(token);
    return token;
}

// The creature of a player flight, and the seat on it.
static constexpr Seat flyer{{8000, 1, 11, 0}, KILN_ATTACH_TARGET_POINT, 0, 3};

// Several riders at once. Nobody waits for a look behind somebody who is already falling, and riders of one creature
// are not something the others are stuck in.
static void several_riders() {
    struct Shared : Game {
        // One volume query a step, as kiln.queries has it: whoever comes first takes it.
        bool query = true;
        std::vector<KilnEntity> looked, stood;
        std::map<KilnEntity, std::vector<KilnEntity>> told;
        std::map<KilnEntity, bool> freed;
        void abandon(const Key&) { ++abandoned; }
        void forget(const Key&) { ++forgotten; }
        bool standing_here(const Key& k, const Key&, bool) {
            if (std::exchange(query, false)) stood.push_back(k.child);
            return false;
        }
        Body look(const Key& k, const Key&, const Key* others, uint32_t count) {
            auto& names = told[k.child];
            names.clear();
            for (uint32_t i = 0; i < count; ++i) names.push_back(others[i].child);
            if (!std::exchange(query, false)) return Body::Busy;
            looked.push_back(k.child);
            return look_answer;
        }
    };
    const auto another = [](KilnEntity id) {
        Key key = rider;
        key.child = id;
        return key;
    };
    Recovery service;
    Shared game;
    game.air = true;
    // The first slot's rider got off long ago and is falling; its standing check wants the query in every step.
    const auto early = service.begin(rider, 1, game, flyer);
    assert(service.prepare(early, false, 90, game));
    service.detached(early, game);
    // Two more sit on one creature, a third on another, and all are forced off in the same step.
    Seat other_flyer = flyer;
    ++other_flyer.parent.child;
    const auto a = service.begin(another(2), 2, game, other_flyer), b = service.begin(another(3), 3, game, other_flyer);
    Seat third_flyer = flyer;
    third_flyer.parent.child += 2;
    const auto c = service.begin(another(4), 4, game, third_flyer);
    for (const auto token : {a, b, c}) {
        assert(token && service.prepare(token, true, 100, game));
        service.detached(token, game);
    }
    for (uint32_t clock = 101; clock <= 103; ++clock) {
        game.query = true;
        service.tick(clock, game);
        assert(game.stood.empty());  // the query of these steps belongs to the looks
    }
    assert(game.looked == (std::vector<KilnEntity>{2, 3, 4}));
    assert(game.told[2] == std::vector<KilnEntity>{3} && game.told[3] == std::vector<KilnEntity>{2} && game.told[4].empty());
    game.query = true;
    service.tick(104, game);
    assert(game.stood == std::vector<KilnEntity>{1} && game.moves.empty());
    for (const auto token : {early, a, b, c}) assert(service.outcome(token) == Outcome::None);
}

// A ride's end since 0.2.0-dev.33.28: the Falling hold, the protected fall after a forced end in the air, and the chosen exits.
static void flight_protection_cases() {
    // A normal end on the ground is 0.2.0-dev.33.27's, all of it: the velocity stays held until the rider stands, is on
    // the ground for a moment, loses protection, or five seconds have passed. No look, no creature named to the checks.
    enum class Over { Standing, Grounded, Lost, Late };
    for (const auto over : {Over::Standing, Over::Grounded, Over::Lost, Over::Late}) for (const bool chosen : {false, true}) {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game, flyer);
        assert(token && (chosen ? service.prepare_exit(token, KILN_ATTACH_EXIT_NORMAL, 100, game)
                                : service.prepare(token, false, 100, game)));
        service.detached(token, game);
        service.tick(101, game);
        assert(service.outcome(token) == Outcome::None && game.last_left == Key{} && !game.last_left_air);
        uint32_t clock = 102;
        if (over == Over::Standing) game.here = true;
        if (over == Over::Grounded) {
            game.ground = true;
            for (; clock < 102 + GroundedClocks; ++clock) service.tick(clock, game);
        }
        if (over == Over::Lost) game.protection_ok = false;
        if (over == Over::Late) {
            service.tick(99 + LandingClocks, game);
            clock = 100 + LandingClocks;
        }
        assert(service.outcome(token) == Outcome::None && game.releases == 0);
        service.tick(clock, game);
        assert(service.outcome(token) == (over == Over::Standing ? Outcome::Standing : Outcome::Released));
        assert(game.releases == 1 && game.falls.empty() && !game.looks && game.moves.empty());
        assert(service.faulted() == (over == Over::Lost));
    }
    static_assert(LandingClocks == 300);
    // A normal end in the air: the velocity is held while the removal is unconfirmed and left to the game in the very
    // step the rider is off, once.
    for (bool through_tick : {false, true}) {
        Recovery service;
        Game game;
        game.air = true;
        const auto token = service.begin(rider, 1, game, flyer);
        assert(token && service.prepare(token, false, 100, game));
        service.tick(101, game);
        assert(game.falls.empty());
        if (through_tick) service.detached(token), service.tick(102, game);
        else service.detached(token, game);
        assert(game.falls == std::vector<bool>{true});
        service.tick(103, game);
        assert(game.falls == std::vector<bool>{true} && game.moves.empty() && !game.looks);
        game.here = true;
        service.tick(104, game);
        assert(service.outcome(token) == Outcome::Standing && game.releases == 1);
        assert(game.last_left == flyer.parent && game.last_left_air);
    }
    // Forced in the air (80 m, 3 m or over a slope alike: the core asks no height): a clear body falls at once, and
    // nothing is placed. The creature left is named to the standing check, as airborne.
    {
        Recovery service;
        Game game;
        game.air = true;
        const auto token = service.begin(rider, 1, game, flyer);
        assert(service.prepare(token, true, 100, game));
        service.detached(token, game);
        assert(game.falls.empty());  // held until the one look
        service.tick(101, game);
        assert(game.looks == 1 && game.falls == std::vector<bool>{true} && game.moves.empty() && game.last_left == flyer.parent);
        service.tick(102, game);
        assert(game.looks == 1 && service.outcome(token) == Outcome::None && game.last_left_air);
        game.ground = true;
        for (uint32_t clock = 103; clock <= 103 + GroundedClocks; ++clock) service.tick(clock, game);
        assert(service.outcome(token) == Outcome::Released && game.releases == 1 && game.moves.empty());
    }
    // No answer: the protected fall after five steps, never a placement.
    {
        Recovery service;
        Game game;
        game.air = true;
        game.look_answer = Body::Unknown;
        const auto token = service.begin(rider, 1, game, flyer);
        service.prepare(token, true, 100, game);
        service.detached(token, game);
        for (uint32_t clock = 101; clock <= 104; ++clock) service.tick(clock, game);
        assert(game.falls.empty() && game.looks == 4);
        service.tick(105, game);
        assert(game.looks == 5 && game.falls == std::vector<bool>{true} && game.moves.empty());
    }
    // A step whose one query went to somebody else is no look: it doesn't use up one of the five, and the rider still
    // gets a real answer. Nor does it hold the rider up without end.
    {
        Recovery service;
        Game game;
        game.air = true;
        game.look_answer = Body::Busy;
        const auto token = service.begin(rider, 1, game, flyer);
        service.prepare(token, true, 100, game);
        service.detached(token, game);
        for (uint32_t clock = 101; clock <= 110; ++clock) service.tick(clock, game);
        assert(game.falls.empty() && game.looks == 10);
        game.look_answer = Body::Unknown;
        for (uint32_t clock = 111; clock <= 114; ++clock) service.tick(clock, game);
        assert(game.falls.empty());
        game.look_answer = Body::Stuck;
        service.tick(115, game);
        assert(game.moves.size() == 1 && game.falls.empty());
    }
    {
        Recovery service;
        Game game;
        game.air = true;
        game.look_answer = Body::Busy;
        const auto token = service.begin(rider, 1, game, flyer);
        service.prepare(token, true, 100, game);
        service.detached(token, game);
        for (uint32_t clock = 101; clock <= 100 + LookWaits; ++clock) service.tick(clock, game);
        assert(game.falls.empty());
        service.tick(101 + LookWaits, game);
        assert(game.falls == std::vector<bool>{true} && game.moves.empty());
    }
    // A teleport took the rider off, from a creature high up or on the ground: protected until they stand at the target
    // or the longest hold is over, the velocity is the game's at once, and no recovery moves them, not even out of rock.
    for (const bool air : {false, true}) for (const bool stands : {false, true}) {
        Recovery service;
        Game game;
        game.air = air;
        game.look_answer = Body::Stuck;
        const auto token = service.begin(rider, 1, game, flyer);
        assert(service.prepare_exit(token, KILN_ATTACH_EXIT_TELEPORTED, 100, game));
        service.tick(101, game);
        assert(game.falls.empty());
        service.detached(token, game);
        assert(game.falls == std::vector<bool>{true});
        for (uint32_t clock = 102; clock < 100 + 2 * LandingClocks; ++clock) {
            service.tick(clock, game);
            assert(service.outcome(token) == Outcome::None && !game.releases);
        }
        // The creature went on with a forced end of its own (it died): that one places nobody either.
        assert(service.prepare(token, true, 100 + 2 * LandingClocks, game));
        game.here = stands;
        if (stands) service.tick(101 + 2 * LandingClocks, game);
        else service.tick(100 + FallClocks, game);
        assert(service.outcome(token) == (stands ? Outcome::Standing : Outcome::Released) && game.releases == 1);
        assert(!game.looks && game.moves.empty() && game.falls.size() == 1 && !service.faulted());
    }
    several_riders();
    // Stuck in something: placed as on the ground, held while it is checked.
    {
        Recovery service;
        Game game;
        game.air = true;
        game.look_answer = Body::Stuck;
        const auto token = service.begin(rider, 1, game, flyer);
        service.prepare(token, true, 100, game);
        service.detached(token, game);
        service.tick(101, game);
        assert(game.moves.size() == 1 && game.falls.empty());
        game.landed = true;
        service.tick(102, game);
        assert(service.outcome(token) == Outcome::Standing && game.falls.empty() && game.releases == 1);
    }
    // ...and with no spot found, its last resort is the protected fall too.
    {
        Recovery service;
        Game game;
        game.air = true;
        game.look_answer = Body::Stuck;
        game.nearby = game.escape = game.engine = Place::Refused;
        const auto token = service.begin(rider, 1, game, flyer);
        service.prepare(token, true, 100, game);
        service.detached(token, game);
        service.tick(101, game);
        assert(game.abandoned == 1 && game.falls == std::vector<bool>{true} && service.outcome(token) == Outcome::None);
    }
    // Forced on the ground: no look, placed as before, and with no spot found the last resort is 0.2.0-dev.33.27's too.
    {
        Recovery service;
        Game game;
        game.nearby = game.escape = game.engine = Place::Refused;
        const auto token = forced(service, game, 100);
        service.tick(101, game);
        service.tick(100 + LandingClocks, game);
        assert(service.outcome(token) == Outcome::None);
        service.tick(101 + LandingClocks, game);
        assert(!game.looks && game.falls.empty() && service.outcome(token) == Outcome::Released && game.releases == 1);
    }
    // In the air it is Falling.
    {
        Recovery service;
        Game game;
        game.air = true;
        const auto token = service.begin(rider, 1, game, flyer);
        assert(service.prepare(token, true, 100, game));
        service.detached(token, game);
        service.tick(101, game);
        assert(game.falls == std::vector<bool>{true});
        // Falling lasts past five seconds...
        service.tick(101 + 400, game);
        assert(service.outcome(token) == Outcome::None && game.releases == 0);
        // ...and as long as the longest fall there is: the whole height of the world (2560 m) at the game's top fall
        // speed (20 m/s), with the first seconds of it slower.
        static_assert(FallClocks > (2560 / 20 + 2) * 60);
        service.tick(101 + FallClocks - 1, game);
        assert(service.outcome(token) == Outcome::None);
        service.tick(101 + FallClocks, game);
        assert(service.outcome(token) == Outcome::Released && game.releases == 1);
    }
    // The rider's death ends a fall at once.
    {
        Recovery service;
        Game game;
        game.air = true;
        const auto token = forced(service, game, 100, flyer);
        service.tick(101, game);
        game.state = Live::Dead;
        service.tick(102, game);
        assert(service.outcome(token) == Outcome::Ended && game.releases == 1);
    }
    // A removal still unconfirmed when the deadline passes: the velocity stays held until the rider is off, and on the
    // ground until the hold ends.
    for (const bool air : {true, false}) {
        Recovery service;
        Game game;
        game.air = air;
        const auto token = service.begin(rider, 1, game, flyer);
        service.prepare(token, true, 100, game);
        service.tick(100 + DeadlineClocks, game);
        assert(game.abandoned == 1 && game.falls.empty());
        service.detached(token, game);
        assert(game.falls == (air ? std::vector<bool>{true} : std::vector<bool>{}));
    }
    // A normal end while the creature flies (no landing asked first) is the same protected fall.
    {
        Recovery service;
        Game game;
        game.air = true;
        const auto token = service.begin(rider, 1, game, flyer);
        service.prepare(token, false, 100, game);
        service.detached(token, game);
        assert(game.falls == std::vector<bool>{true} && !game.looks);
    }
    // SafeFall on the ground: free at once, held until they stand. LetGo: the hold goes with the detach, and nothing more is done.
    {
        Recovery service;
        Game game;
        const auto safe = service.begin(rider, 1, game, flyer);
        assert(service.prepare_exit(safe, KILN_ATTACH_EXIT_SAFE_FALL, 100, game));
        service.detached(safe, game);
        assert(game.falls == std::vector<bool>{true} && service.outcome(safe) == Outcome::None && game.releases == 0);
        service.tick(101, game);
        assert(!game.looks && game.moves.empty());  // on the ground there is no look
    }
    // SafeFall in the air takes the forced end's look first: the game checks only the mount's collider against the
    // world, so the rider can be inside a deck the body stopped under. A clear body box: the protected fall.
    {
        Recovery service;
        Game game;
        game.air = true;
        const auto token = service.begin(rider, 1, game, flyer);
        assert(service.prepare_exit(token, KILN_ATTACH_EXIT_SAFE_FALL, 100, game));
        service.detached(token, game);
        assert(game.falls.empty());  // held until the one look
        service.tick(101, game);
        assert(game.looks == 1 && game.falls == std::vector<bool>{true} && game.moves.empty() && game.last_left == flyer.parent);
        game.here = true;
        service.tick(102, game);
        assert(game.looks == 1 && service.outcome(token) == Outcome::Standing && game.releases == 1);
    }
    // ...no answer: the same fall after five steps.
    {
        Recovery service;
        Game game;
        game.air = true;
        game.look_answer = Body::Unknown;
        const auto token = service.begin(rider, 1, game, flyer);
        service.prepare_exit(token, KILN_ATTACH_EXIT_SAFE_FALL, 100, game);
        service.detached(token, game);
        for (uint32_t clock = 101; clock <= 104; ++clock) service.tick(clock, game);
        assert(game.falls.empty() && game.looks == 4);
        service.tick(105, game);
        assert(game.looks == 5 && game.falls == std::vector<bool>{true} && game.moves.empty());
    }
    // ...something in the body box: they are placed, and the exit stays the player's own.
    {
        Recovery service;
        Game game;
        game.air = true;
        game.look_answer = Body::Stuck;
        const auto token = service.begin(rider, 1, game, flyer);
        service.prepare_exit(token, KILN_ATTACH_EXIT_SAFE_FALL, 100, game);
        service.detached(token, game);
        service.tick(101, game);
        assert(game.moves.size() == 1 && game.falls.empty());
        game.landed = true;
        service.tick(102, game);
        assert(service.outcome(token) == Outcome::Standing && game.falls.empty() && game.releases == 1);
    }
    // ...with no spot, or with the providers gone, the last resort is the fall.
    for (const bool lost : {false, true}) {
        Recovery service;
        Game game;
        game.air = true;
        game.look_answer = lost ? Body::Unknown : Body::Stuck;
        game.nearby = game.escape = game.engine = Place::Refused;
        const auto token = service.begin(rider, 1, game, flyer);
        service.prepare_exit(token, KILN_ATTACH_EXIT_SAFE_FALL, 100, game);
        service.detached(token, game);
        service.tick(101, game);
        if (lost) service.provider_lost(102, game);
        assert(game.abandoned == 1 && game.falls == std::vector<bool>{true} && service.outcome(token) == Outcome::None);
        const int looked = game.looks;
        service.tick(103, game);
        assert(game.looks == looked && game.moves.empty());
    }
    // LetGo never looks, in the air neither.
    {
        Recovery service;
        Game game;
        game.air = true;
        game.look_answer = Body::Stuck;
        const auto token = service.begin(rider, 1, game, flyer);
        service.prepare_exit(token, KILN_ATTACH_EXIT_LET_GO, 100, game);
        service.detached(token, game);
        service.tick(101, game);
        assert(!game.looks && game.moves.empty() && service.outcome(token) == Outcome::Released);
    }
    for (bool through_tick : {false, true}) {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game, flyer);
        assert(service.prepare_exit(token, KILN_ATTACH_EXIT_LET_GO, 100, game));
        service.tick(101, game);
        assert(service.outcome(token) == Outcome::None && game.releases == 0);  // held until it is off
        if (through_tick) service.detached(token), service.tick(102, game);
        else service.detached(token, game);
        assert(service.outcome(token) == Outcome::Released && game.releases == 1 && game.falls.empty() && service.empty());
    }
    // A forced end after a chosen exit changes nothing, and a chosen exit never downgrades a forced end.
    {
        Recovery service;
        Game game;
        const auto token = forced(service, game, 100);
        assert(service.prepare_exit(token, KILN_ATTACH_EXIT_LET_GO, 101, game));
        service.tick(101, game);
        assert(service.outcome(token) == Outcome::None && game.moves.size() == 1);
    }
    // Boarding again from a fall: the same hold, carried again.
    {
        Recovery service;
        Game game;
        game.air = true;
        const auto token = service.begin(rider, 1, game, flyer);
        service.prepare(token, false, 100, game);
        service.detached(token, game);
        const auto again = service.begin(rider, 2, game, flyer);
        assert(again && again != token && game.releases == 0 && game.falls == (std::vector<bool>{true, false}));
    }
    // Lost protection during the look is a fault, as everywhere else.
    {
        Recovery service;
        Game game;
        game.air = true;
        game.look_answer = Body::Unknown;
        const auto token = forced(service, game, 100, flyer);
        game.protection_ok = false;
        service.tick(101, game);
        assert(service.faulted() && service.outcome(token) == Outcome::None && game.falls == std::vector<bool>{true});
    }
    // Protection that is out for a few steps of a fall doesn't end it: the hold stays, and the fall is protected again as
    // soon as the fall book is. Out for good, it goes as every hold does.
    for (const bool returns : {true, false}) for (const bool voluntary : {true, false}) {
        Recovery service;
        Game game;
        game.air = true;
        const auto token = service.begin(rider, 1, game, flyer);
        assert(voluntary ? service.prepare_exit(token, KILN_ATTACH_EXIT_SAFE_FALL, 100, game)
                         : service.prepare(token, true, 100, game));
        service.detached(token, game);
        service.tick(101, game);
        game.protection_ok = false;
        for (uint32_t clock = 102; clock < 105; ++clock) service.tick(clock, game);
        assert(service.outcome(token) == Outcome::None && !game.releases && service.faulted());
        assert(service.reopen_when_idle());  // nobody rides: new rides wait no longer, and one outage is told once
        service.tick(105, game);
        assert(!service.faulted());
        game.protection_ok = returns;
        for (uint32_t clock = 106; clock < 5000; ++clock) service.tick(clock, game);
        assert(service.outcome(token) == Outcome::None && !game.releases);
        game.ground = true;
        service.tick(5000, game);
        service.tick(5000 + GroundedClocks, game);
        assert(service.outcome(token) == Outcome::Released && game.releases == 1 && service.empty());
    }
    // The provider lost while the rider still sits on a creature in the air: the fall that follows knows it left one.
    {
        Recovery service;
        Game game;
        game.air = true;
        const auto token = service.begin(rider, 1, game, flyer);
        assert(service.provider_lost(101, game));
        service.detached(token, game);
        assert(game.falls == std::vector<bool>{true});
        service.tick(102, game);
        assert(game.last_left == flyer.parent && game.last_left_air);
    }
    // The provider lost during the look: released into the fall.
    {
        Recovery service;
        Game game;
        game.air = true;
        game.look_answer = Body::Unknown;
        const auto token = forced(service, game, 100, flyer);
        assert(!service.provider_lost(101, game));
        assert(game.falls == std::vector<bool>{true} && service.outcome(token) == Outcome::None);
    }
    std::cout << "rider recovery flight protection: PASS\n";
}

// in_care(): the players the game's emergency teleport must leave alone (rider_rock_check.h). From boarding on, for the
// whole ride, and after every way a ride can end until Kiln's rescue is over; from then on the game's own rescue works.
static void care_cases() {
    const auto cared = [](const Recovery& service) {
        assert(!service.in_care(0) && !service.in_care(rider.child + 1));
        return service.in_care(rider.child);
    };
    // Boarding that fails puts nobody in care.
    {
        Recovery service;
        Game game;
        assert(!cared(service));
        game.qualification = false;
        assert(!service.begin(rider, 1, game) && !cared(service));
        game.qualification = true, game.protection_ok = false;
        assert(!service.begin(rider, 1, game) && !cared(service));
    }
    // The whole ride, on the ground and in the air, also while Kiln can't confirm the rider or has lost its protection
    // (carry is revoked then, the rider still sits there).
    for (const bool air : {false, true}) {
        Recovery service;
        Game game;
        game.air = air;
        const auto token = service.begin(rider, 1, game, flyer);
        assert(token && cared(service));
        for (uint32_t clock = 1; clock < 2 * FallClocks; clock += 97) {
            game.state = clock % 3 ? Live::Same : Live::Unknown;
            game.protection_ok = clock % 5 != 0;
            service.tick(clock, game);
            assert(cared(service));
        }
    }
    // The player gets off (nobody is moved): until they stand, or for LandingClocks. In the air the fall protection goes
    // on longer, and the game's rescue is back for whoever then hangs in rock.
    for (const bool air : {false, true}) for (const bool stands : {false, true}) {
        Recovery service;
        Game game;
        game.air = air;
        const auto token = service.begin(rider, 1, game, flyer);
        assert(service.prepare(token, false, 100, game) && cared(service));
        service.tick(101, game);
        assert(cared(service));
        service.detached(token, game);
        assert(cared(service));
        for (uint32_t clock = 102; clock < 100 + LandingClocks; ++clock) {
            service.tick(clock, game);
            assert(cared(service));
        }
        game.here = stands;
        service.tick(100 + LandingClocks, game);
        assert(!cared(service));
        assert(service.outcome(token) == (stands ? Outcome::Standing : air ? Outcome::None : Outcome::Released));
    }
    // A removal nobody confirms: the rider still sits there.
    {
        Recovery service;
        Game game;
        game.air = true;
        const auto token = service.begin(rider, 1, game, flyer);
        assert(service.prepare(token, false, 100, game));
        service.tick(100 + 2 * LandingClocks, game);
        assert(cared(service));
        service.detached(token, game);
        service.tick(101 + 2 * LandingClocks, game);
        assert(!cared(service));
    }
    // SafeFall in the air and a forced end: Kiln's own rescue looks for a spot. In care until the rider stands on it, or
    // until Kiln gives up: every spot refused, or none in time. The fall protection outlasts it.
    enum class Search { Stands, Refused, Late, Lost };
    for (const bool safe_fall : {false, true}) for (const auto search : {Search::Stands, Search::Refused, Search::Late, Search::Lost}) {
        Recovery service;
        Game game;
        game.air = true;  // in the air with something in the body box; on the ground the same search runs without the look
        game.look_answer = Body::Stuck;
        game.nearby = Place::Pending;
        const auto token = service.begin(rider, 1, game, flyer);
        assert(safe_fall ? service.prepare_exit(token, KILN_ATTACH_EXIT_SAFE_FALL, 100, game)
                         : service.prepare(token, true, 100, game));
        service.detached(token, game);
        for (uint32_t clock = 101; clock < 110; ++clock) {
            service.tick(clock, game);
            assert(game.looks == 1 && cared(service));
        }
        uint32_t clock = 110;
        if (search == Search::Stands) {
            game.nearby = Place::Accepted;
            service.tick(clock++, game);
            assert(game.moves.size() == 1 && cared(service));
            game.landed = true;
        }
        if (search == Search::Refused) game.nearby = game.escape = game.engine = Place::Refused;
        if (search == Search::Late) {
            for (; clock < 100 + DeadlineClocks; ++clock) service.tick(clock, game);
            assert(cared(service));
        }
        if (search == Search::Lost) game.protection_ok = false;
        service.tick(clock, game);
        assert(!cared(service) && game.abandoned == (search != Search::Stands));
        assert(service.outcome(token) == (search == Search::Stands ? Outcome::Standing : Outcome::None));
    }
    // Forced off on the ground: the same, without the look.
    {
        Recovery service;
        Game game;
        game.nearby = Place::Pending;
        const auto token = forced(service, game, 100);
        service.tick(101, game);
        assert(cared(service));
        game.nearby = game.escape = game.engine = Place::Refused;
        service.tick(102, game);
        assert(!cared(service) && service.outcome(token) == Outcome::None);
    }
    // Nothing in the rider's body box: a free fall is the game's from the look on.
    for (const auto answer : {Body::Clear, Body::Unknown}) {
        Recovery service;
        Game game;
        game.air = true, game.look_answer = answer;
        forced(service, game, 100, flyer);
        assert(cared(service));
        for (uint32_t clock = 101; clock <= 100 + LookSteps; ++clock) service.tick(clock, game);
        assert(!cared(service) && !service.empty());
    }
    // LetGo asks for no rescue: the game has the player from the step they are off.
    {
        Recovery service;
        Game game;
        game.air = true;
        const auto token = service.begin(rider, 1, game, flyer);
        assert(service.prepare_exit(token, KILN_ATTACH_EXIT_LET_GO, 100, game) && cared(service));
        service.detached(token, game);
        assert(!cared(service) && service.empty());
    }
    // The player dies, leaves, is replaced, or the world ends: on the seat and after it, told by the attachment, found by
    // the tick or by the next validity check.
    for (const auto gone : {Live::Dead, Live::Replaced, Live::WorldEnded}) for (const bool off : {false, true})
        for (const int how : {0, 1, 2}) {
            Recovery service;
            Game game;
            game.nearby = Place::Pending;
            const auto token = off ? forced(service, game, 100) : service.begin(rider, 1, game);
            service.tick(101, game);
            assert(cared(service));
            if (how == 0) {
                service.end_terminal(token, game);
            } else {
                game.state = gone;
                if (how == 1 || off) service.tick(102, game);  // no validity check after the ride
                else assert(!service.valid(token, game));
            }
            assert(!cared(service) && service.empty());
        }
    // The world stops with one rider on a seat and one in the middle of the rescue.
    {
        struct Any : Game {
            void forget(const Key&) { ++forgotten; }
        };
        Recovery service;
        Any game;
        game.nearby = Place::Pending;
        Key other = rider;
        other.child = 2;
        const auto off = service.begin(other, 1, game);
        assert(service.begin(rider, 2, game) && service.prepare(off, true, 100, game));
        service.detached(off);
        service.tick(101, game);
        assert(service.in_care(1) && service.in_care(2));
        service.world_stopped();
        assert(!service.in_care(1) && !service.in_care(2));
    }
    // Two riders: the end of one is not the other's. Boarding again during the rescue keeps the player in care.
    {
        struct Any : Game {
            void forget(const Key&) { ++forgotten; }
        };
        Recovery service;
        Any game;
        Key other = rider;
        other.child = 2;
        const auto first = service.begin(rider, 1, game);
        assert(service.begin(other, 2, game));
        assert(service.prepare(first, false, 100, game));
        service.detached(first);
        service.tick(101, game);
        assert(service.begin(rider, 3, game) && service.in_care(1) && service.in_care(2));
        service.tick(100 + 2 * LandingClocks, game);
        assert(service.in_care(1) && service.in_care(2));
        assert(service.end_terminal(service.token_of(rider), game));
        assert(!service.in_care(1) && service.in_care(2));
    }
    // Kiln's own services go missing: still in care on the seat, and the game's as soon as the rider is off.
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        assert(service.provider_lost(100, game));
        service.tick(100, game);
        assert(cared(service));
        service.detached(token, game);
        service.tick(101, game);
        assert(!cared(service));
    }
}

int main() {
    // A death observed by either mounted check is terminal even if attachment teardown is delayed.
    for (bool tick : {false, true}) {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        game.state = Live::Dead;
        if (tick) service.tick(100, game);
        else assert(!service.valid(token, game));
        assert(service.empty() && service.outcome(token) == Outcome::Ended && game.releases == 1);
        game.state = Live::Same;
        service.detached(token);
        service.tick(101, game);
        assert(game.moves.empty() && !service.worker_valid(token));
    }
    // Getting off needs no checked ground. The rider is never moved and holds no carry: fall protection covers the drop
    // until it stands or the landing window passes. A forced end after the player chose to get off (the mount dies, the
    // owner unloads) does not start placement for it.
    for (bool upgrade : {false, true}) {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        game.nearby = game.escape = game.engine = Place::Refused;
        assert(service.prepare(token, false, 100, game));
        if (upgrade) assert(service.prepare(token, true, 101, game));
        service.detached(token);
        for (uint32_t clock = 102; clock < 100 + LandingClocks; ++clock) service.tick(clock, game);
        assert(game.moves.empty() && game.releases == 0 && service.outcome(token) == Outcome::None);
        assert(!service.faulted());
        service.tick(100 + LandingClocks, game);
        assert(game.moves.empty() && game.releases == 1 && service.outcome(token) == Outcome::Released);
        assert(!service.faulted() && service.empty() && service.begin(rider, 2, game));
    }
    // Lost placement qualification never blocks a voluntary exit. Even a missing detach
    // confirmation cannot extend its fall window.
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        game.qualification = false;
        assert(service.prepare(token, false, 100, game));
        service.tick(100 + LandingClocks - 1, game);
        assert(game.releases == 0 && service.outcome(token) == Outcome::None);
        service.tick(100 + LandingClocks, game);
        assert(game.moves.empty() && game.releases == 1 && service.outcome(token) == Outcome::Released);
        assert(!service.faulted());
    }
    // Boarding again right after getting off: the landing slot ends and the new ride keeps the armed hold.
    // Still on the old mount (the detach not confirmed yet) it cannot board another.
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        assert(service.prepare(token, false, 100, game));
        assert(service.begin(rider, 2, game) == 0);
        service.detached(token);
        service.tick(101, game);
        const auto again = service.begin(rider, 2, game);
        assert(again && again != token && service.valid(again, game) && service.worker_valid(again));
        assert(service.outcome(token) == Outcome::Released && game.releases == 0 && game.moves.empty());
        assert(service.begin(rider, 2, game) == 0);  // the same relation is not admitted twice
        assert(service.begin(rider, 3, game) == 0);  // nor a second ride while this one is on
    }
    // A remount while a forced move is queued cancels that move. A rejected remount leaves
    // the previous rider and protection untouched. A late completion cannot end the new ride.
    {
        Recovery service;
        Game game;
        const auto token = forced(service, game, 100);
        service.tick(101, game);
        assert(game.moves.size() == 1);
        game.qualification = false;
        assert(!service.begin(rider, 2, game) && !game.releases && !game.forgotten);
        game.qualification = true;
        const auto again = service.begin(rider, 2, game);
        assert(again && service.outcome(token) == Outcome::Released && game.forgotten == 1 && !game.releases);
        service.detached(token);
        game.landed = true;
        service.tick(102, game);
        assert(service.valid(again, game) && service.end_terminal(again, game) && game.releases == 1);
    }
    // Only the exact admitted rider gets off this way: an unknown or replaced identity is refused, nothing moves.
    for (Live state : {Live::Unknown, Live::Replaced}) {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        game.state = state;
        assert(!service.prepare(token, false, 100, game));
        assert(game.moves.empty());
        assert(state == Live::Replaced ? service.outcome(token) == Outcome::Ended && game.releases == 1
                                       : game.releases == 0);
    }
    // An unreadable roster cannot prove either standing or lost protection. The hold can arm
    // again on the next exact step, and an outage does not extend the deadline.
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        assert(service.prepare(token, false, 100, game));
        service.detached(token);
        game.state = Live::Unknown;
        game.protection_ok = false;
        service.tick(101, game);
        assert(!service.faulted() && !game.releases && !game.here_calls);
        game.state = Live::Same;
        game.protection_ok = true;
        service.tick(102, game);
        assert(game.here_calls == 1 && !game.releases);
        service.tick(100 + LandingClocks, game);
        assert(game.releases == 1 && !service.faulted());
    }
    // Losing fall protection during a voluntary exit is the system fault it is for any recovery: the slot ends and new
    // rides are held until every rider is off (here at once); the rider is still never moved.
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        assert(service.prepare(token, false, 100, game));
        service.detached(token);
        game.protection_ok = false;
        service.tick(101, game);
        assert(game.moves.empty() && service.outcome(token) == Outcome::Released && service.faulted());
        game.protection_ok = true;
        assert(service.begin(rider, 2, game) == 0);
        assert(service.empty() && service.reopen_when_idle() && !service.faulted() && !service.reopen_when_idle());
        assert(service.begin(rider, 3, game));
    }
    // Admission needs qualification and protection; nothing moves or releases on a refusal.
    {
        Recovery service;
        Game game;
        game.qualification = false;
        assert(service.begin(rider, 1, game) == 0);
        game.qualification = true;
        game.qualified_alternate = false;
        assert(service.begin(rider, 1, game) == 0);
        game.qualified_alternate = true;
        game.protection_ok = false;
        assert(service.begin(rider, 1, game) == 0);
        assert(game.moves.empty() && game.releases == 0);
    }
    // A voluntary exit revokes carry at once and never displaces the rider; it ends when the rider stands.
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        assert(token && service.valid(token, game));
        std::thread([&] { assert(service.worker_valid(token)); }).join();
        assert(service.begin(rider, 2, game) == 0);
        game.nearby = game.engine = Place::Refused;
        assert(service.prepare(token, false, 101, game));
        assert(!service.valid(token, game));
        std::thread([&] { assert(!service.worker_valid(token)); }).join();
        service.tick(102, game);
        assert(game.moves.empty() && game.here_calls == 0);  // still attached: standing is not asked yet
        service.detached(token);
        service.tick(103, game);
        assert(game.moves.empty() && game.releases == 0);
        game.here = true;
        service.tick(104, game);
        assert(game.moves.empty() && game.releases == 1 && service.outcome(token) == Outcome::Standing);
        service.detached(token);
        service.tick(105, game);
        assert(game.moves.empty() && game.releases == 1);
    }
    // The ladder: nearby, escape above the blocker, the engine destination, then a fresh nearby search around where
    // the rider is now. A refused route is
    // skipped in the same tick; a failed native verification takes the next rung.
    {
        Recovery service;
        Game game;
        game.nearby = Place::Refused;
        const auto token = forced(service, game, 100);
        service.tick(101, game);
        assert(game.moves.size() == 1 && game.moves[0] == Destination::Escape);
        service.tick(102, game);
        assert(game.moves.size() == 1);  // the accepted move has no result yet
        game.refused = true;
        service.tick(103, game);
        assert(game.moves.size() == 2 && game.moves[1] == Destination::EngineDestination);
        game.refused = true;
        game.nearby = Place::Accepted;  // the fresh search around the rider's new position finds a candidate
        service.tick(104, game);
        assert(game.moves.size() == 3 && game.moves[2] == Destination::Nearby);
        game.refused = true;
        service.tick(105, game);
        // Ladder exhausted: no further displacement. The rider is released where it is, like a normal dismount, with
        // fall protection for the drop; nothing is sealed and nobody is held.
        assert(game.moves.size() == 3 && game.releases == 0 && game.abandoned == 1 && !service.faulted());
        assert(service.outcome(token) == Outcome::None);
        for (uint32_t clock = 106; clock < 110; ++clock) service.tick(clock, game);
        assert(game.moves.size() == 3 && game.releases == 0);
        game.here = true;
        service.tick(110, game);
        assert(game.releases == 1 && service.outcome(token) == Outcome::LateStanding && service.empty());
        assert(!service.faulted());
        const auto remount = service.begin(rider, 3, game);
        assert(remount && remount != token && service.valid(remount, game));
    }
    // Released where it is and never verified standing: protection goes once the landing window has passed.
    {
        Recovery service;
        Game game;
        game.nearby = game.escape = game.engine = Place::Refused;
        const auto token = forced(service, game, 100);
        service.tick(101, game);
        assert(game.abandoned == 1 && service.outcome(token) == Outcome::None && !service.faulted());
        service.tick(101 + LandingClocks - 1, game);
        assert(game.releases == 0 && service.outcome(token) == Outcome::None);
        service.tick(101 + LandingClocks, game);
        assert(game.moves.empty() && game.releases == 1 && service.outcome(token) == Outcome::Released);
        assert(service.empty() && !service.faulted());
    }
    // Once the game has the released rider on the ground (its own Grounded flag, no Kiln check of that ground) for
    // GroundedClocks, the drop is over: protection goes and the player moves freely. A bounce (off the creature, say)
    // restarts the count. In the air, protection holds for the whole landing window (the test above).
    {
        Recovery service;
        Game game;
        game.nearby = game.escape = game.engine = Place::Refused;
        const auto token = forced(service, game, 100);
        service.tick(101, game);
        assert(game.abandoned == 1 && service.outcome(token) == Outcome::None);
        game.ground = true;
        service.tick(102, game);
        service.tick(110, game);
        game.ground = false;
        service.tick(111, game);
        game.ground = true;
        service.tick(112, game);
        service.tick(112 + GroundedClocks - 1, game);
        assert(service.outcome(token) == Outcome::None && game.releases == 0);
        service.tick(112 + GroundedClocks, game);
        assert(service.outcome(token) == Outcome::Released && game.releases == 1 && !service.faulted());
        assert(game.moves.empty());
    }
    // Getting off works the same: on the ground for GroundedClocks ends it long before the landing window. Still on
    // the mount (the detach not confirmed), the game's ground under the mount does not count.
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        assert(service.prepare(token, false, 100, game));
        game.ground = true;
        service.tick(101, game);
        service.tick(101 + GroundedClocks, game);
        assert(service.outcome(token) == Outcome::None && game.releases == 0);
        service.detached(token);
        service.tick(120, game);
        service.tick(120 + GroundedClocks, game);
        assert(service.outcome(token) == Outcome::Released && game.releases == 1);
        static_assert(120 + GroundedClocks < 100 + LandingClocks);
    }
    // Concurrent forced exits with no spot: each rider is released where it is, nothing holds anyone else, and each
    // ends on its own (standing, or the landing window).
    {
        struct PerRiderGame : Game {
            KilnEntity standing_entity = 0;
            bool standing_here(const Key& k, const Key&, bool) { ++here_calls; return k.child == standing_entity; }
            void abandon(const Key&) { ++abandoned; }
            void forget(const Key&) { ++forgotten; }
        } multi;
        multi.nearby = multi.escape = multi.engine = Place::Refused;
        Recovery multi_svc;
        auto second = rider;
        ++second.child;
        auto third = rider;
        third.child += 2;
        const auto m1 = multi_svc.begin(rider, 1, multi);
        const auto m2 = multi_svc.begin(second, 2, multi);
        assert(m1 && m2);
        assert(multi_svc.prepare(m1, true, 100, multi) && multi_svc.prepare(m2, true, 100, multi));
        multi_svc.detached(m1);
        multi_svc.detached(m2);
        multi_svc.tick(101, multi);
        assert(multi.abandoned == 2 && !multi_svc.faulted() && multi.releases == 0);
        const auto m3 = multi_svc.begin(third, 3, multi);
        assert(m3);
        multi.standing_entity = rider.child;
        multi_svc.tick(102, multi);
        assert(multi_svc.outcome(m1) == Outcome::LateStanding && multi_svc.outcome(m2) == Outcome::None);
        multi_svc.tick(101 + LandingClocks, multi);
        assert(multi_svc.outcome(m2) == Outcome::Released && multi.releases == 2 && multi_svc.valid(m3, multi));
    }
    {
        // A rider released where it is that then leaves or is replaced ends there (Ended), with nothing held.
        Recovery service;
        Game game;
        game.nearby = game.escape = game.engine = Place::Refused;
        const auto token = forced(service, game, 100);
        service.tick(101, game);
        assert(service.outcome(token) == Outcome::None && !service.faulted());
        game.state = Live::Replaced;
        service.tick(102, game);
        assert(service.outcome(token) == Outcome::Ended && service.empty() && !service.faulted());
        game.state = Live::Same;
        assert(service.begin(rider, 2, game) != 0);
    }
    // A full ladder of failed moves is bounded at MaxMoves accepted displacements.
    {
        Recovery service;
        Game game;
        const auto token = forced(service, game, 100);
        for (uint32_t clock = 101; clock < 130; ++clock) {
            service.tick(clock, game);
            game.refused = true;
        }
        assert(game.moves.size() == MaxMoves);
        assert(game.moves[0] == Destination::Nearby && game.moves[1] == Destination::Escape &&
               game.moves[2] == Destination::EngineDestination && game.moves[3] == Destination::Nearby);
        assert(service.outcome(token) == Outcome::None && game.abandoned == 1 && game.releases == 0);
        assert(!service.faulted());
    }
    // A pending search keeps its rung and the deadline still ends placement attempts.
    {
        Recovery service;
        Game game;
        game.nearby = Place::Pending;
        const auto token = forced(service, game, 100);
        // A repeated forced exit cannot extend the deadline.
        assert(service.prepare(token, true, 150, game));
        for (uint32_t clock = 101; clock < 100 + DeadlineClocks; ++clock) service.tick(clock, game);
        assert(game.moves.empty() && service.outcome(token) == Outcome::None);
        service.tick(100 + DeadlineClocks, game);
        // No spot in time: released where it is, nothing sealed; protection covers the landing window.
        assert(game.moves.empty() && service.outcome(token) == Outcome::None && !service.faulted());
        assert(game.abandoned == 1 && game.releases == 0);
        service.tick(100 + DeadlineClocks + LandingClocks, game);
        assert(service.outcome(token) == Outcome::Released && game.releases == 1);
    }
    // A move must settle before the deadline. An unconfirmed move is canceled even if it was just queued.
    {
        Recovery service;
        Game game;
        game.nearby = Place::Pending;
        const auto token = forced(service, game, 100);
        service.tick(100 + DeadlineClocks - 2, game);
        game.nearby = Place::Accepted;
        service.tick(100 + DeadlineClocks - 1, game);
        assert(game.moves.size() == 1);
        service.tick(100 + DeadlineClocks - 1, game);
        assert(service.outcome(token) == Outcome::None && game.releases == 0);
        game.landed = true;
        service.tick(100 + DeadlineClocks - 1, game);
        assert(service.outcome(token) == Outcome::Standing && game.releases == 1);
    }
    {
        Recovery service;
        Game game;
        game.nearby = Place::Pending;
        const auto token = forced(service, game, 100);
        game.nearby = Place::Accepted;
        service.tick(100 + DeadlineClocks - 1, game);
        service.tick(100 + DeadlineClocks, game);
        assert(game.moves.size() == 1 && service.outcome(token) == Outcome::None && game.releases == 0);
        assert(game.abandoned == 1 && !service.faulted());
    }
    {
        Recovery service;
        Game game;
        const auto token = forced(service, game, 100);
        service.tick(101, game);
        game.landed = true;
        service.tick(100 + DeadlineClocks, game);
        assert(service.outcome(token) == Outcome::None && game.abandoned == 1 && game.releases == 0);
    }
    // Still attached at the deadline: no displacement ever; released where it is with protection for the landing.
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        assert(service.prepare(token, true, 100, game));
        for (uint32_t clock = 101; clock <= 100 + DeadlineClocks; ++clock) service.tick(clock, game);
        assert(game.moves.empty() && service.outcome(token) == Outcome::None && game.releases == 0);
        assert(game.abandoned == 1 && !service.faulted());
        assert(game.here_calls == 0);  // an attached rider is not judged standing
        service.detached(token);
        game.here = true;
        service.tick(500, game);
        assert(service.outcome(token) == Outcome::LateStanding && game.releases == 1);
    }
    // A detach that never confirms ends the release at the deadline plus the landing window from the exit.
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        assert(service.prepare(token, true, 100, game));
        for (uint32_t clock = 101; clock < 100 + DeadlineClocks + LandingClocks; ++clock) service.tick(clock, game);
        assert(service.outcome(token) == Outcome::None && game.releases == 0);
        service.tick(100 + DeadlineClocks + LandingClocks, game);
        assert(game.moves.empty() && service.outcome(token) == Outcome::Released && game.releases == 1);
        assert(!service.faulted() && game.here_calls == 0);
    }
    // Wraparound of the simulation clock.
    {
        Recovery service;
        Game game;
        game.nearby = game.escape = game.engine = Place::Refused;
        const uint32_t start = UINT32_MAX - 5;
        const auto token = forced(service, game, start);
        service.tick(start + 1, game);
        assert(service.outcome(token) == Outcome::None && game.abandoned == 1 && game.moves.empty());
        service.tick(start + 1 + LandingClocks - 1, game);
        assert(service.outcome(token) == Outcome::None && game.releases == 0);
        service.tick(start + 1 + LandingClocks, game);
        assert(service.outcome(token) == Outcome::Released && game.releases == 1);
    }
    // The exact identity ended: release without a move. A replacement is unaffected and idempotent.
    for (auto end : {Live::Replaced, Live::Dead, Live::WorldEnded}) {
        Recovery service;
        Game game;
        game.nearby = Place::Pending;
        const auto token = forced(service, game, 100);
        service.tick(101, game);
        game.state = end;
        service.tick(102, game);
        assert(game.releases == 1 && game.moves.empty() && service.outcome(token) == Outcome::Ended);
        game.state = Live::Same;
        game.nearby = Place::Accepted;
        const auto next = service.begin(rider, 2, game);
        assert(next && next != token && !service.faulted());
        service.detached(token);
        assert(!service.prepare(token, true, 103, game));
        service.tick(103, game);
        assert(service.valid(next, game) && game.moves.empty() && game.releases == 1);
    }
    // An unknown identity cannot be moved; at the deadline it is released where it is, protection kept for the landing,
    // nothing sealed.
    {
        Recovery service;
        Game game;
        const auto token = forced(service, game, 100);
        game.state = Live::Unknown;
        service.tick(100 + DeadlineClocks, game);
        assert(!service.faulted() && game.moves.empty() && game.releases == 0 && game.abandoned == 1);
        game.state = Live::Same;
        game.here = true;
        service.tick(100 + DeadlineClocks + 1, game);
        assert(service.outcome(token) == Outcome::LateStanding && game.releases == 1);
    }
    // Missing identity during a pending displacement withdraws its proof immediately.
    {
        Recovery service;
        Game game;
        game.nearby = Place::Accepted;
        const auto token = forced(service, game, 100);
        service.tick(101, game);
        assert(game.moves.size() == 1);
        game.state = Live::Unknown;
        service.tick(102, game);
        assert(service.outcome(token) == Outcome::None && game.abandoned == 1 && !game.releases);
        game.state = Live::Replaced;
        service.tick(103, game);
        assert(service.outcome(token) == Outcome::Ended && game.releases == 1 && game.moves.size() == 1);
    }
    // Lost protection while recovering ends Kiln's moves and the recovery, and is a system fault: new rides are held
    // only until every rider is off.
    {
        Recovery service;
        Game game;
        game.nearby = Place::Pending;
        const auto token = forced(service, game, 100);
        game.protection_ok = false;
        service.tick(101, game);
        assert(service.faulted() && game.moves.empty() && game.abandoned == 1);
        assert(service.outcome(token) == Outcome::Released && service.empty() && game.releases == 1);
        game.protection_ok = true;
        assert(service.begin(rider, 2, game) == 0);
        assert(service.reopen_when_idle() && !service.faulted());
        assert(service.begin(rider, 3, game) != 0);
    }
    // The hold lasts while anyone still rides, and lifts by itself once the last rider is off.
    {
        struct PerRiderGame : Game {
            void abandon(const Key&) { ++abandoned; }
            void forget(const Key&) { ++forgotten; }
        } multi;
        multi.nearby = Place::Pending;
        Recovery service;
        auto second = rider;
        ++second.child;
        const auto riding = service.begin(second, 5, multi);
        const auto token = forced(service, multi, 100);
        assert(riding);
        multi.protection_ok = false;
        service.tick(101, multi);
        assert(service.faulted() && service.outcome(token) == Outcome::Released && !service.empty());
        assert(!service.worker_valid(riding));  // its carry authority is revoked, it is not moved or ended
        multi.protection_ok = true;
        assert(!service.reopen_when_idle() && service.faulted());
        auto third = rider;
        third.child += 2;
        assert(service.begin(third, 2, multi) == 0);
        assert(service.prepare(riding, false, 102, multi));
        service.detached(riding);
        assert(!service.empty() && !service.riding());
        assert(service.reopen_when_idle() && !service.faulted() && service.begin(third, 3, multi) != 0);
    }
    // Losing fall protection while released where it is (landing) ends it as Released and latches the same fault.
    {
        Recovery service;
        Game game;
        game.nearby = game.escape = game.engine = Place::Refused;
        const auto token = forced(service, game, 100);
        service.tick(101, game);
        assert(service.outcome(token) == Outcome::None && !service.faulted());
        game.protection_ok = false;
        service.tick(102, game);
        assert(service.outcome(token) == Outcome::Released && service.empty() && service.faulted());
        game.protection_ok = true;
        assert(service.begin(rider, 2, game) == 0);
        assert(service.reopen_when_idle() && service.begin(rider, 3, game) != 0);
    }
    // Owner unload or provider loss: worker permits close at once; protection is retained.
    {
        Recovery service;
        Game game;
        assert(!service.provider_lost(80, game) && !service.faulted());
        const auto token = service.begin(rider, 1, game);
        assert(token && service.worker_valid(token));
        assert(service.provider_lost(100, game) && service.faulted());
        std::thread([&] { assert(!service.worker_valid(token)); }).join();
        assert(!service.provider_lost(120, game) && game.releases == 0);
        service.detached(token);
        assert(service.reopen_when_idle());
        service.tick(121, game);
        assert(game.moves.empty() && game.abandoned == 1);
        game.here = true;
        service.tick(122, game);
        assert(game.releases == 1 && service.outcome(token) == Outcome::LateStanding && service.empty());
        assert(!service.faulted() && service.begin(rider, 3, game) != 0);
    }
    // World stop drops everything; an old token never addresses the next world's rider.
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        service.world_stopped();
        assert(service.empty() && !service.worker_valid(token));
        auto next = rider;
        ++next.world;
        const auto newer = service.begin(next, 2, game);
        assert(newer && newer != token && service.worker_valid(newer));
        service.detached(token);
        assert(service.worker_valid(newer));
    }
    // World stop ends every recovery; a system fault outlives it only until the idle check re-opens rides.
    {
        Recovery service;
        Game game;
        game.nearby = game.escape = game.engine = Place::Refused;
        const auto token = forced(service, game, 100);
        service.tick(101, game);
        assert(service.outcome(token) == Outcome::None && !service.faulted());
        service.world_stopped();
        assert(service.empty() && !service.faulted() && service.outcome(token) == Outcome::Ended);
        auto next = rider;
        ++next.world;
        const auto newer = service.begin(next, 2, game);
        assert(newer && newer != token && service.worker_valid(newer));
        game.rider_key = next;
        assert(service.provider_lost(110, game) && service.faulted());
        service.world_stopped();
        assert(service.empty() && service.faulted());
        ++next.world;
        assert(service.begin(next, 3, game) == 0);
        assert(service.reopen_when_idle() && service.begin(next, 4, game) != 0);
    }
    // Releasing a rider where it is ends placement for good: the provider is told at once, so a resubmission it still
    // holds (a transient refusal that kept waiting on budget past the deadline) or a move in flight can neither land after
    // the deadline nor keep standing_here() false forever. The rider then reaches LateStanding.
    {
        Recovery service;
        Game game;
        const auto token = forced(service, game, 100);
        service.tick(101, game);
        assert(game.moves.size() == 1);
        game.placing = true;
        for (uint32_t clock = 102; clock < 100 + DeadlineClocks; ++clock) service.tick(clock, game);
        assert(service.outcome(token) == Outcome::None && game.abandoned == 0);
        service.tick(100 + DeadlineClocks, game);
        assert(service.outcome(token) == Outcome::None && game.abandoned == 1 && !game.placing);
        game.here = true;
        service.tick(100 + DeadlineClocks + 1, game);
        assert(service.outcome(token) == Outcome::LateStanding && game.releases == 1 && game.moves.size() == 1);
    }
    // Every way placement stops tells the provider: an exhausted ladder, a deadline, lost protection.
    {
        Recovery service;
        Game game;
        game.nearby = game.escape = game.engine = Place::Refused;
        forced(service, game, 100);
        service.tick(101, game);
        assert(!service.faulted() && game.abandoned == 1);
    }
    {
        Recovery service;
        Game game;
        game.nearby = Place::Pending;
        forced(service, game, 100);
        game.protection_ok = false;
        service.tick(101, game);
        assert(service.faulted() && game.abandoned == 1);
    }
    // A rider that dies while its removal is still unconfirmed ends there: the next life (the same entity, generation
    // and session after a respawn) inherits no protection, no seal and no move.
    {
        Recovery service;
        Game game;
        const auto token = service.begin(rider, 1, game);
        assert(service.prepare(token, true, 100, game));
        game.state = Live::Dead;
        service.tick(101, game);
        assert(service.outcome(token) == Outcome::Ended && game.releases == 1 && !service.faulted());
        game.state = Live::Same;
        service.detached(token);
        for (uint32_t clock = 102; clock <= 100 + DeadlineClocks + 10; ++clock) service.tick(clock, game);
        assert(game.moves.empty() && game.releases == 1 && !service.faulted() && service.empty());
    }
    // Immediate terminal end (e.g. CHILD_DIED/DISCONNECTED during prepare_end) releases protection and forgets provider
    // state right away, and failed begin() (unqualified or failed acquire) leaves zero slots/holds behind.
    {
        Recovery service;
        Game game;
        game.qualification = false;
        assert(service.begin(rider, 1, game) == 0 && service.empty() && game.releases == 0);
        game.qualification = true;
        const auto token = service.begin(rider, 1, game);
        assert(token != 0 && service.worker_valid(token));
        assert(service.end_terminal(token, game));
        assert(!service.worker_valid(token) && service.empty() && service.outcome(token) == Outcome::Ended &&
               game.releases == 1 && !service.faulted());
        assert(!service.end_terminal(token, game));
        const auto next = service.begin(rider, 2, game);
        assert(next != 0 && next != token && service.worker_valid(next));
    }
    flight_protection_cases();
    care_cases();
    drill_service_guards();
    player_service_path();
    std::cout << "rider recovery: PASS\n";
}
