// SPDX-License-Identifier: MIT
// The production rider recovery provider (rider_recovery_provider.cpp) over fake landing checks and a fake server step.
// The fakes keep the landing contract (rider_landing.h): check() stamps the candidate with the current step, a guarded
// move is accepted only on that step or the next one, one move is in flight at a time, and the result arrives on a
// later step.
#include "../attachment_rider.h"
#include "../rider_carry_settings.h"
#include "../rider_landing.h"
#include "../rider_landing_checks.h"
#include "../rider_recovery_destinations.h"
#include "../kiln_world_airborne_internal.h"
#include "../kiln_world_rides_internal.h"
#include "../rider_recovery_teleport.h"
#include "../world_internal.h"
#include "../wraps.h"
#include "services/kiln_labbot.h"
#include "services/kiln_players.h"

#include <cassert>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <limits>
#include <unistd.h>
#include <cstring>
#include <deque>
#include <filesystem>
#include <fstream>
#include <string>
#include <string_view>

namespace kw {
void rider_recovery_provider_ready();
void rider_recovery_provider_stop();
void rider_recovery_provider_pre();
bool rider_recovery_lab_admission();
bool rider_recovery_player_carry();
bool rider_recovery_guard_primed();
bool rider_recovery_riders_expected();
attachments::RiderAdmission rider_recovery_admission();
}

namespace {

uint64_t step = 100;
bool on_tick = true;
uint32_t inside_program = 0;
const RiderRecoveryDestinationsApi* provider = nullptr;
const KilnWorldRidesInternalApi* rides = nullptr;

bool KILN_CALL on_tick_thread() { return on_tick; }
KilnResult KILN_CALL tick_info(KilnTickInfo* out) {
    out->world_kind = KILN_WORLD_SERVER;
    out->step = step;
    out->clock = static_cast<uint32_t>(step * 2);
    return KILN_OK;
}
// ---- the fake lab server: kiln.labbot, the stock teleport guard and the kiln data folder ----
bool labbot_present = false;      // kiln.labbot registered (deploy-server.sh installs it on policy "any" labs only)
uint32_t labbot_available = 0;    // policy "any", a lab port and a running world
KilnResult KILN_CALL labbot_status(KilnLabBotStatus* out) {
    out->available = labbot_available;
    return KILN_OK;
}
KilnPlayerInputSession lab_session{11, 92, 1, 64, 42, 0};
KilnPlayerStateApi lab_input() {
    KilnPlayerStateApi t{};
    t.header = {sizeof(KilnPlayerStateApi), KILN_PLAYERSTATE_VERSION};
    t.input_session = [](KilnEntity, KilnPlayerInputSession* out) -> KilnResult {
        *out = lab_session;
        return KILN_OK;
    };
    return t;
}
auto state_api = lab_input();
KilnLabBotApi make_labbot() {
    KilnLabBotApi t{};
    t.header = {sizeof(KilnLabBotApi), KILN_LABBOT_VERSION};
    t.status = &labbot_status;
    t.list = [](KilnLabBotInfo* rows, uint32_t capacity, uint32_t* n) -> KilnResult {
        assert(capacity && rows[0].size == sizeof(KilnLabBotInfo));
        rows[0].id = 1;
        rows[0].joined_step = 12;
        rows[0].in_game_step = 90;
        rows[0].phase = KILN_LABBOT_IN_GAME;
        rows[0].entity = 1;
        rows[0].slot = 0;
        rows[0].player = 64;
        rows[0].machine = 42;
        *n = 1;
        return KILN_OK;
    };
    return t;
}
auto labbot = make_labbot();
uint32_t guard_asked = 0;         // stock teleport guard readiness requests (the first one installs its wrap)
bool guard_installed = false;     // the wrap is active (a step after the first request on a real server)
bool KILN_CALL guard_ready() {
    ++guard_asked;
    return guard_installed;
}
RiderRecoveryTeleportApi make_teleport() {
    RiderRecoveryTeleportApi t{};
    t.header = {sizeof(RiderRecoveryTeleportApi), kRiderRecoveryTeleportVersion};
    t.ready = &guard_ready;
    return t;
}
const RiderRecoveryTeleportApi teleport = make_teleport();
std::filesystem::path data_dir;   // <kiln data>
std::filesystem::path kiln_dir;   // <game>/kiln (kiln.json)
// kiln.players: the roster snapshot. players_present: the service is registered; the record for entity 1 mirrors
// lab_session (the bot's in-game record) unless player_record says otherwise.
bool players_present = false;
KilnPlayer in_game_record() {
    KilnPlayer p{};
    p.size = sizeof p;
    p.entity = 1, p.slot = 0, p.state = KILN_PLAYER_IN_GAME, p.flags = KILN_PLAYER_FROM_RECORDS;
    p.handle = 64, p.joined_step = 92;
    return p;
}
KilnPlayer player_record = in_game_record();
KilnPlayersApi make_players() {
    KilnPlayersApi t{};
    t.header = {sizeof(KilnPlayersApi), KILN_PLAYERS_VERSION};
    t.get = [](KilnEntity e, KilnPlayer* out) -> KilnResult {
        if (e != player_record.entity) return KILN_ERR_NOT_FOUND;
        *out = player_record;
        return KILN_OK;
    };
    return t;
}
auto players_api = make_players();

const void* KILN_CALL service(KilnStr name, uint32_t) {
    const std::string_view id(name.ptr, name.len);
    if (id == KILN_PLAYERSTATE_SERVICE) return &state_api;
    if (id == KILN_LABBOT_SERVICE) return labbot_present ? &labbot : nullptr;
    if (id == kRiderRecoveryTeleportService) return &teleport;
    if (id == KILN_PLAYERS_SERVICE) return players_present ? &players_api : nullptr;
    return nullptr;
}
KilnResult KILN_CALL register_service(KilnOwner, KilnStr name, const void* table) {
    if (std::string_view(name.ptr, name.len) == kRiderRecoveryDestinationsService)
        provider = static_cast<const RiderRecoveryDestinationsApi*>(table);
    if (std::string_view(name.ptr, name.len) == KILN_WORLD_RIDES_INTERNAL_SERVICE)
        rides = static_cast<const KilnWorldRidesInternalApi*>(table);
    return KILN_OK;
}
KilnResult KILN_CALL path(int32_t kind, char* buffer, size_t capacity, size_t* out_len) {
    if (kind != KILN_PATH_DATA && kind != KILN_PATH_KILN) return KILN_ERR_UNAVAILABLE;
    const std::string text = (kind == KILN_PATH_DATA ? data_dir : kiln_dir).string();
    if (text.size() > capacity) return KILN_ERR_UNAVAILABLE;
    std::memcpy(buffer, text.data(), text.size());
    *out_len = text.size();
    return KILN_OK;
}

KilnApi make_api() {
    KilnApi api{};
    api.size = sizeof api;
    api.on_tick_thread = &on_tick_thread;
    api.tick_info = &tick_info;
    api.service = &service;
    api.register_service = &register_service;
    api.path = &path;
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
double mount_collider_radius = 0.0;       // horizontal distance from rider (100,100) blocked by mount's own collider
bool voxel_support = true;
const char* refusal = "";                 // last_refusal()
bool refuse_next = false;                 // the next final revalidation refuses with `refusal`
kw::landing::Verdict verify_answer = kw::landing::Verdict::Clear;
const char* verify_why = "NotGrounded";   // why a Pending verification waits
KilnVec3 verify_here{};                   // rider position reported by verify() probe
std::deque<kw::landing::Verdict> grounds; // ground ray answers in order (then Clear)
std::deque<kw::landing::Verdict> los_answers; // line_of_sight answers in order (then Clear)
uint32_t ground_rays = 0;                 // ground rays cast
uint32_t los_rays = 0;                    // horizontal LOS rays cast
const char* check_blocked_why = "Blocked"; // reason returned when check_answer != Clear
kw::landing::Candidate last_submitted{};  // last candidate passed to landing::move()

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
KilnResult open_result = KILN_ERR_UNAVAILABLE;
KilnResult core_entity_open(uint64_t, KilnEntity, KilnObjectRef*) { return open_result; }
const void* component(KilnEntity, uint32_t, uint32_t*) { return nullptr; }
int64_t m_to_fixed(double m) { return static_cast<int64_t>(std::llround(m * 4294967296.0)); }
uint64_t KILN_CALL game_world_session(uint32_t) { return 11; }
uint32_t KILN_CALL in_program() { return inside_program; }

namespace landing {
bool rider_position(const KilnAttachmentKey&, KilnVec3* at) {
    *at = {100.0, 50.0, 100.0};
    return true;
}
Verdict ground(const KilnAttachmentKey&, const KilnVec3& from, double, double* hit, const char** why) {
    ++ground_rays;
    auto v = Verdict::Clear;
    if (!grounds.empty()) v = grounds.front(), grounds.pop_front();
    *why = v == Verdict::Pending ? "RayBudget" : v == Verdict::Clear ? "" : "NoGround";
    if (v == Verdict::Clear) *hit = from.y - 0.5 - kGroundGap;
    return v;
}
Verdict line_of_sight(const KilnAttachmentKey&, const KilnVec3&, const KilnVec3&, const char** why) {
    ++los_rays;
    auto v = Verdict::Clear;
    if (!los_answers.empty()) v = los_answers.front(), los_answers.pop_front();
    *why = v == Verdict::Pending ? "RayBudget" : v == Verdict::Clear ? "" : "PathBlocked";
    return v;
}
Verdict check(Candidate& c, const char** why) {
    if (c.route == recover::Destination::Nearby) {
        const auto los = line_of_sight(c.rider, {}, {}, why);
        if (los != Verdict::Clear) return los;
    }
    if (mount_collider_radius > 0.0) {
        const double fx = static_cast<double>(c.feet[0]) / 4294967296.0;
        const double fz = static_cast<double>(c.feet[2]) / 4294967296.0;
        if (std::hypot(fx - 100.0, fz - 100.0) < mount_collider_radius) {
            *why = "ColliderInBody";
            return Verdict::Blocked;
        }
    }
    *why = check_answer == Verdict::Clear ? "" : check_blocked_why;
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
    last_submitted = c;
    refusal = "";
    *ticket = flight.ticket;
    return KILN_OK;
}
bool moving() { return flight.ticket != 0; }
const char* last_refusal() { return refusal; }
Left last_left{};                     // what verify(), grounded() and clear_body() were told about the creature left
recover::Body body_answer = recover::Body::Clear;
Verdict verify(const KilnAttachmentKey&, const Candidate*, const char** why, Probe* probe, const Left& left) {
    last_left = left;
    if (probe) {
        *probe = {};
        probe->here = verify_here;
    }
    *why = verify_answer == Verdict::Pending ? verify_why : "";
    return verify_answer;
}
// The provider's way to refuse a move still in flight for a rider whose placement is over.
void abandon(uint64_t ticket) {
    if (ticket && flight.ticket == ticket) flight.abandoned = true;
}
bool grounded_answer = false;
bool grounded(const KilnAttachmentKey&, const Left& left) {
    last_left = left;
    return grounded_answer;
}
bool start_answer = false;            // free_start(): the creature's feet are above the rider's, at y 52
bool free_start(const KilnAttachmentKey&, const Left&, KilnVec3* start) {
    if (start_answer) *start = {101.0, 52.0, 100.0};
    return start_answer;
}
std::vector<KilnEntity> last_others;
recover::Body clear_body(const KilnAttachmentKey&, const Left& left, const KilnAttachmentKey* others, uint32_t count,
                         const char** why) {
    last_left = left;
    last_others.clear();
    for (uint32_t i = 0; i < count; ++i) last_others.push_back(others[i].entity);
    *why = body_answer == recover::Body::Stuck ? "VoxelInBody" : "";
    return body_answer;
}
}  // namespace landing
namespace airborne {
uint32_t riding_bits = 99;  // what the provider told the internal world table at its start
void set_riding(uint32_t bits) { riding_bits = bits; }
}  // namespace airborne
}  // namespace kw

using kw::landing::Verdict;
using kw::recover::Destination;
using kw::recover::Place;

static const KilnAttachmentKey rider{1, 3, 11, 12};
static const KilnAttachmentKey kNoCreature{};

static void reset() {
    step = 100;
    kw::rider_recovery_provider_stop();
    flight = {};
    moves = 0;
    slab.clear();
    check_answer = Verdict::Clear;
    mount_collider_radius = 0.0;
    voxel_support = true;
    refusal = "";
    refuse_next = false;
    verify_answer = Verdict::Clear;
    verify_why = "NotGrounded";
    verify_here = {};
    grounds.clear();
    los_answers.clear();
    ground_rays = 0;
    los_rays = 0;
    check_blocked_why = "Blocked";
    last_submitted = {};
}

// <kiln data>/kiln.world/rider-mortal-admission-lab, the lab-only admission marker.
static void marker(bool present) {
    std::error_code ec;
    std::filesystem::create_directories(data_dir / "kiln.world", ec);
    const auto file = data_dir / "kiln.world" / "rider-mortal-admission-lab";
    if (present) std::ofstream(file).put('\n');
    else std::filesystem::remove(file, ec);
}

// <game>/kiln/kiln.json; nullptr removes it.
static void kiln_json(const char* text) {
    std::error_code ec;
    std::filesystem::create_directories(kiln_dir, ec);
    const auto file = kiln_dir / "kiln.json";
    if (text) std::ofstream(file, std::ios::binary | std::ios::trunc) << text;
    else std::filesystem::remove(file, ec);
}

// kiln.world starting with the marker and kiln.json as they are now (both are read once, at start).
static void start_world_service(bool with_marker) {
    marker(with_marker);
    kw::rider_recovery_provider_stop();
    kw::rider_recovery_provider_ready();
}

// Server Pres; returns the stock teleport guard readiness requests they made.
static uint32_t pres(int n) {
    const uint32_t before = guard_asked;
    for (int i = 0; i < n; ++i) {
        kw::rider_recovery_provider_pre();
        ++step;
    }
    return guard_asked - before;
}

// The lab source (player carry off here, so it is the only one): a disposable lab admits its bots only with kiln.labbot
// available (policy "any" and a lab port) and the lab-only marker present when kiln.world started. Without both, Pre
// never touches the stock teleport program; with both, the first server Pre installs the guard, so the first admission
// after a start is not refused.
static void lab_admission_gating() {
    KilnAttachmentRequest request{};
    request.size = sizeof request;
    request.target = KILN_ATTACH_TARGET_ROOT;
    request.flags = KILN_ATTACH_INHERIT_SCALE;
    request.point = 0;
    request.parent = {8000, 1, rider.world, 0};
    request.child = rider;
    request.offset.orientation[3] = 1.0f;

    // The lab source alone: player carry is off in kiln.json, so only a marked lab admits (its bots).
    kiln_json(R"({"riding": {"playerCarry": false}})");
    // A player's server: no kiln.labbot at all.
    labbot_present = false, labbot_available = 0, guard_installed = false;
    start_world_service(false);
    assert(!kw::rider_recovery_player_carry() && !kw::rider_recovery_admission().any());
    assert(!kw::rider_recovery_lab_admission() && !provider->seat(&request) && pres(3) == 0);
    // An open invalidated by a layout change does not prove replacement.
    kw::open_result = KILN_ECS_ERR_STALE;
    assert(provider->live(&rider) == kw::recover::Live::Unknown);
    kw::open_result = KILN_ERR_NOT_FOUND;
    assert(provider->live(&rider) == kw::recover::Live::Replaced);
    kw::open_result = KILN_ERR_UNAVAILABLE;
    // The marker alone does not open it without a lab.
    start_world_service(true);
    assert(kw::rider_recovery_lab_admission());
    assert(!provider->seat(&request) && pres(3) == 0);
    // kiln.labbot installed but unavailable (no lab port, policy not "any", or no world): still refused.
    labbot_present = true;
    assert(!provider->seat(&request) && pres(3) == 0);
    // A lab without the marker: refused, and the stock teleport program is never wrapped.
    labbot_available = 1;
    start_world_service(false);
    assert(!kw::rider_recovery_lab_admission() && !provider->seat(&request) && pres(3) == 0);
    // A marker created after kiln.world started does not count.
    marker(true);
    assert(!provider->seat(&request) && pres(3) == 0);
    // A lab with the marker at start: the first server Pre asks for the guard and keeps asking until it is
    // installed, then stops; admission is open.
    start_world_service(true);
    assert(pres(1) == 1);
    assert(pres(1) == 1);
    guard_installed = true;
    assert(pres(1) == 1);
    assert(pres(5) == 0);
    assert(!provider->seat(&request)); // a marked lab is insufficient, even on a root
    request.child.player_session = kiln::entitystamp::player(lab_session.connection, lab_session.joined_step);
    assert(provider->seat(&request));
    // v1 before gear visibility, then the exact prefix through input_session.
    state_api.header.size = offsetof(KilnPlayerStateApi, gear_visibility);
    assert(provider->seat(&request));
    state_api.header.size = offsetof(KilnPlayerStateApi, read_input);
    assert(provider->seat(&request));
    --state_api.header.size;
    assert(!provider->seat(&request));
    state_api = lab_input();
    ++state_api.header.version;
    assert(!provider->seat(&request));
    state_api = lab_input();
    state_api.input_session = nullptr;
    assert(!provider->seat(&request));
    state_api = lab_input();
    // v1 labbot before drive/drive_sample (56 B), then the exact prefix through list (48 B).
    labbot.header.size = offsetof(KilnLabBotApi, drive);
    assert(provider->seat(&request));
    labbot.header.size = offsetof(KilnLabBotApi, list) + sizeof(labbot.list);
    assert(provider->seat(&request));
    --labbot.header.size;
    assert(!provider->seat(&request));
    labbot = make_labbot();
    ++labbot.header.version;
    assert(!provider->seat(&request));
    labbot = make_labbot();
    ++lab_session.peer;
    assert(!provider->seat(&request));
    --lab_session.peer;
    auto stale = request;
    stale.child.world = stale.parent.world = 10;
    assert(!provider->seat(&stale));
    auto invalid = request;
    invalid.offset.orientation[3] = 0;
    assert(!provider->seat(&invalid));
    assert(!provider->seat(nullptr));
    // seat() obeys the same phase_ok() rule as every sibling provider entry point.
    on_tick = false;
    assert(!provider->seat(&request));
    on_tick = true;
    inside_program = 1;
    assert(!provider->seat(&request));
    inside_program = 0;
    assert(provider->seat(&request));
    KilnAttachmentRequest short_request = request;
    short_request.size = 4;
    assert(!provider->seat(&short_request));
    // A point requires the exact synthetic connection even on a marked lab server.
    KilnAttachmentRequest point_request = request;
    point_request.target = KILN_ATTACH_TARGET_POINT;
    point_request.flags = 0;
    point_request.point = 5;
    point_request.child = rider;
    assert(!provider->seat(&point_request));
    point_request.child.player_session = kiln::entitystamp::player(lab_session.connection, lab_session.joined_step);
    assert(provider->seat(&point_request));
    ++lab_session.peer;
    assert(!provider->seat(&point_request));
    --lab_session.peer;
    point_request.flags = KILN_ATTACH_INHERIT_SCALE;
    assert(!provider->seat(&point_request));
    point_request.flags = 0;
    point_request.point = 36;
    assert(!provider->seat(&point_request));
    point_request.point = 5;
    labbot_available = 0;
    assert(!provider->seat(&point_request));
    labbot_available = 1;
    KilnAttachmentRequest bad_scale = request;
    bad_scale.flags = 0;
    assert(!provider->seat(&bad_scale));
    KilnAttachmentRequest bad_point = request;
    bad_point.point = 1;
    assert(!provider->seat(&bad_point));
    KilnAttachmentRequest nan_offset = request;
    nan_offset.offset.position[1] = std::numeric_limits<float>::quiet_NaN();
    assert(!provider->seat(&nan_offset));
    // kiln.labbot becoming unavailable closes it again at once.
    labbot_available = 0;
    assert(!provider->seat(&request));
    labbot_available = 1;
    assert(provider->seat(&request));
    // The next server world installs its own guard (the wrap ends with the world).
    guard_installed = false;
    kw::rider_recovery_provider_stop();
    assert(pres(1) == 1);
    guard_installed = true;
    assert(pres(1) == 1 && pres(3) == 0);
    // Back to a player's server for the placement cases.
    labbot_present = false, labbot_available = 0;
    kiln_json(nullptr);
    start_world_service(false);
    std::puts("PASS lab mortal admission: marker at start and kiln.labbot available, guard installed at the first Pre");
}

// kiln.json "riding": {"playerCarry": ...}: on by default; a side section overrides the top level; a wrong type or a
// broken file keeps the default (and says so).
static void carry_settings() {
    using kw::rider_settings::carry;
    assert(carry("", true).players && !carry("", true).from_file && carry("", true).note.empty());
    assert(carry("{}", true).players && carry("{}", true).note.empty());
    assert(!carry(R"({"riding": {"playerCarry": false}})", true).players);
    assert(carry(R"({"riding": {"playerCarry": false}})", true).from_file);
    assert(carry(R"({"riding": {"playerCarry": true}})", false).players);
    // Comments, as the core reads kiln.json.
    assert(!carry("{\n  // server owners\n  \"riding\": {\"playerCarry\": false} /* off */\n}", true).players);
    // The side's own section wins on that side only.
    const char* split = R"({"riding": {"playerCarry": false}, "server": {"riding": {"playerCarry": true}}})";
    assert(carry(split, true).players && !carry(split, false).players);
    const char* client_off = R"({"client": {"riding": {"playerCarry": false}}})";
    assert(carry(client_off, true).players && !carry(client_off, false).players);
    // A side section without the key keeps the top level.
    assert(!carry(R"({"riding": {"playerCarry": false}, "server": {"riding": {}}})", true).players);
    // Wrong types: the default (or the top level) stays, and the note names the key.
    const auto wrong = carry(R"({"riding": {"playerCarry": "no"}})", true);
    assert(wrong.players && !wrong.from_file && wrong.note.find("riding.playerCarry") != std::string::npos);
    const auto side_wrong = carry(R"({"riding": {"playerCarry": false}, "server": {"riding": {"playerCarry": 0}}})", true);
    assert(!side_wrong.players && side_wrong.note.find("server.riding.playerCarry") != std::string::npos);
    const auto not_object = carry(R"({"riding": true})", true);
    assert(not_object.players && not_object.note.find("riding is not an object") != std::string::npos);
    const auto broken = carry(R"({"riding": {"playerCarry": false})", true);
    assert(broken.players && broken.note.find("not valid JSON") != std::string::npos);
    assert(carry("[1, 2]", true).players && carry("[1, 2]", true).note.empty());
    std::puts("PASS kiln.json riding.playerCarry: default on, side sections, comments, wrong types keep the default");

    // riding.playerFlight: the same rules, key by key.
    assert(carry("", true).flight && carry("{}", true).flight && carry(client_off, true).flight);
    const auto off = carry(R"({"riding": {"playerFlight": false}})", true);
    assert(!off.flight && off.players && off.note.empty());
    const char* split_flight = R"({"riding": {"playerFlight": false}, "server": {"riding": {"playerFlight": true}}})";
    assert(carry(split_flight, true).flight && !carry(split_flight, false).flight);
    const char* client_flight = R"({"client": {"riding": {"playerFlight": false}}})";
    assert(carry(client_flight, true).flight && !carry(client_flight, false).flight);
    const auto one_each = carry(R"({"riding": {"playerCarry": false}, "server": {"riding": {"playerFlight": false}}})", true);
    assert(!one_each.players && !one_each.flight);
    const auto wrong_flight = carry(R"({"riding": {"playerFlight": "no", "playerCarry": false}})", true);
    assert(wrong_flight.flight && !wrong_flight.players && wrong_flight.note.find("riding.playerFlight") != std::string::npos);
    const auto broken_flight = carry(R"({"riding": {"playerFlight": false})", true);
    assert(broken_flight.flight && broken_flight.note.find("not valid JSON") != std::string::npos);

    // kiln.world's start hands both switches to the internal world table; a missing file is the defaults.
    kiln_json(nullptr);
    start_world_service(false);
    assert(kw::airborne::riding_bits == (KILN_WORLD_RIDING_CARRY | KILN_WORLD_RIDING_FLIGHT));
    kiln_json(R"({"riding": {"playerFlight": false}})");
    start_world_service(false);
    assert(kw::airborne::riding_bits == KILN_WORLD_RIDING_CARRY && kw::rider_recovery_player_carry());
    kiln_json(R"({"riding": {"playerCarry": false}})");
    start_world_service(false);
    assert(kw::airborne::riding_bits == KILN_WORLD_RIDING_FLIGHT);
    kiln_json(nullptr);
    start_world_service(false);
    std::puts("PASS kiln.json riding.playerFlight: default on, side sections, wrong types; both switches reach the table");
}

// The player source (player carry on, the default): a real player's server admits the exact in-game player of the
// request through kiln.players and kiln.playerstate, root and point seats alike; the guard installs at the first Pre.
// Player carry off: no admission and the stock teleport program is never wrapped. On a marked lab, a slot with a live
// bot is admitted only as that bot; a bot roster outage refuses (it never falls through to the player source).
static void player_admission() {
    KilnAttachmentRequest request{};
    request.size = sizeof request;
    request.target = KILN_ATTACH_TARGET_ROOT;
    request.flags = KILN_ATTACH_INHERIT_SCALE;
    request.parent = {8000, 1, rider.world, 0};
    request.child = rider;
    request.child.player_session = kiln::entitystamp::player(lab_session.connection, lab_session.joined_step);
    request.offset.orientation[3] = 1.0f;
    KilnAttachmentRequest point = request;
    point.target = KILN_ATTACH_TARGET_POINT;
    point.flags = 0;
    point.point = 5;

    // No kiln.json: player carry on.
    labbot_present = false, labbot_available = 0, guard_installed = false, players_present = true;
    kiln_json(nullptr);
    start_world_service(false);
    assert(kw::rider_recovery_player_carry() && kw::rider_recovery_admission().players &&
           !kw::rider_recovery_admission().lab);
    // The guard installs at the first server Pre (asked until ready), before any rider asks.
    assert(!kw::rider_recovery_guard_primed());
    assert(pres(1) == 1);
    guard_installed = true;
    assert(pres(1) == 1 && kw::rider_recovery_guard_primed());
    assert(pres(3) == 0);
    assert(provider->seat(&request) && provider->seat(&point));
    // Not this player's session stamp (another join in the slot): refused.
    auto other_join = request;
    other_join.child.player_session = kiln::entitystamp::player(lab_session.connection, lab_session.joined_step + 1);
    assert(!provider->seat(&other_join));
    auto no_stamp = request;
    no_stamp.child.player_session = 0;
    assert(!provider->seat(&no_stamp));
    // The roster's record must be the same in-game record.
    player_record.joined_step = 91;
    assert(!provider->seat(&request));
    player_record = in_game_record();
    player_record.handle = 128;
    assert(!provider->seat(&request));
    player_record = in_game_record();
    player_record.state = KILN_PLAYER_LEAVING;
    assert(!provider->seat(&request));
    player_record = in_game_record();
    player_record.flags = 0;  // a log-only record proves no join
    assert(!provider->seat(&request));
    player_record = in_game_record();
    player_record.entity = 2;  // the roster no longer lists the slot
    assert(!provider->seat(&request));
    player_record = in_game_record();
    // Outages refuse: no roster, no input session.
    players_present = false;
    assert(!provider->seat(&request));
    players_present = true;
    players_api.header.size = offsetof(KilnPlayersApi, get);
    assert(!provider->seat(&request));
    players_api = make_players();
    ++players_api.header.version;
    assert(!provider->seat(&request));
    players_api = make_players();
    state_api.input_session = [](KilnEntity, KilnPlayerInputSession*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    assert(!provider->seat(&request));
    state_api = lab_input();
    // The live session is another world's or another slot's.
    lab_session.world_session = 10;
    assert(!provider->seat(&request));
    lab_session.world_session = 11;
    lab_session.connection = 65;
    assert(!provider->seat(&request));
    lab_session.connection = 64;
    assert(provider->seat(&request));
    // A labbot that is installed but not on a marked lab does not stand in the way of real players.
    labbot_present = true, labbot_available = 1;
    assert(provider->seat(&request));
    // A marked lab with player carry on: the slot's live bot is admitted as the exact lab rider (stamp and machine);
    // with its machine changed it is refused, never re-admitted as a player.
    start_world_service(true);
    assert(kw::rider_recovery_admission().lab && kw::rider_recovery_admission().players);
    assert(pres(1) == 1 && kw::rider_recovery_guard_primed());
    assert(provider->seat(&request));
    ++lab_session.peer;
    assert(!provider->seat(&request));
    --lab_session.peer;
    // A bot roster outage on a marked lab refuses even a real player.
    labbot.header.size = offsetof(KilnLabBotApi, list);
    assert(!provider->seat(&request));
    labbot = make_labbot();
    // A real player in another slot of a marked lab: the bot roster does not list it, so the player source admits.
    const KilnPlayerInputSession bot_session = lab_session;
    lab_session = {11, 30, 2, 65, 7, 0};
    player_record = in_game_record();
    player_record.entity = 2, player_record.slot = 1, player_record.handle = 65, player_record.joined_step = 30;
    auto second = request;
    second.child = {2, 3, 11, kiln::entitystamp::player(65, 30)};
    assert(provider->seat(&second));
    lab_session = bot_session;
    player_record = in_game_record();
    labbot_present = false, labbot_available = 0;

    // Player carry off: no player is admitted and the stock teleport program is never wrapped.
    kiln_json(R"({"riding": {"playerCarry": false}})");
    guard_installed = false;
    start_world_service(false);
    assert(!kw::rider_recovery_player_carry() && !kw::rider_recovery_admission().any());
    assert(!provider->seat(&request) && !provider->seat(&point) && pres(3) == 0 && !kw::rider_recovery_guard_primed());
    // A server section turns it back on for the server world.
    kiln_json(R"({"riding": {"playerCarry": false}, "server": {"riding": {"playerCarry": true}}})");
    start_world_service(false);
    assert(kw::rider_recovery_player_carry() && pres(1) == 1);
    guard_installed = true;
    assert(pres(1) == 1 && provider->seat(&request));
    // A broken kiln.json keeps the default (on).
    kiln_json("{ not json");
    start_world_service(false);
    assert(kw::rider_recovery_player_carry());
    // Restore a player's server without the player roster for the placement cases.
    kiln_json(nullptr);
    players_present = false;
    start_world_service(false);
    std::puts("PASS player admission: exact in-game player record, root and point seats, player carry off closes it");
}

// The legacy v2 probe still checks a nearby destination without submitting a move.
// Voluntary exits have no dependency on this probe.
static void legacy_nearby_probe() {
    reset();
    // A successful probe submits no move.
    assert(provider->can_place(&rider, Destination::Nearby, 0));
    assert(ground_rays >= 1 && !flight.ticket && moves == 0);
    // A ground ray alone cannot clear a path through a blocked or unverified body.
    voxel_support = false;
    assert(!provider->can_place(&rider, Destination::Nearby, 0));
    voxel_support = true;
    check_answer = Verdict::Blocked;
    assert(!provider->can_place(&rider, Destination::Nearby, 0));
    check_answer = Verdict::Pending;
    assert(!provider->can_place(&rider, Destination::Nearby, 0));
    check_answer = Verdict::Clear;
    assert(provider->can_place(&rider, Destination::Nearby, 0));
    // No ground under any nearby offset (a bridge over a gorge, deep water): the probe fails.
    grounds.assign(kw::landing::nearby_offsets.size(), Verdict::Blocked);
    assert(!provider->can_place(&rider, Destination::Nearby, 0));
    // Ground only under the last offset is enough.
    grounds.assign(kw::landing::nearby_offsets.size() - 1, Verdict::Blocked);
    assert(provider->can_place(&rider, Destination::Nearby, 0));
    // A ray the budget holds back is not a destination: refused now, the probe resumes next step.
    grounds = {Verdict::Pending};
    assert(!provider->can_place(&rider, Destination::Nearby, 0));
    assert(provider->can_place(&rider, Destination::Nearby, 0));
    // F1: ground behind a solid wall (PathBlocked) fails the probe; LOS RayBudget also refuses.
    los_answers.assign(kw::landing::nearby_offsets.size(), Verdict::Blocked);
    assert(!provider->can_place(&rider, Destination::Nearby, 0));
    los_answers = {Verdict::Blocked, Verdict::Clear};
    assert(provider->can_place(&rider, Destination::Nearby, 0));
    los_answers = {Verdict::Pending};
    assert(!provider->can_place(&rider, Destination::Nearby, 0));
    los_answers.clear();
    // Respect the shared budget without starting over at a permanently blocked first offset.
    los_answers = {Verdict::Blocked, Verdict::Pending};
    assert(!provider->can_place(&rider, Destination::Nearby, 0));
    const auto rays = ground_rays;
    los_answers.assign(kw::landing::nearby_offsets.size(), Verdict::Blocked);
    assert(!provider->can_place(&rider, Destination::Nearby, 0));
    assert(ground_rays - rays == kw::landing::nearby_offsets.size() - 1);
    los_answers.clear();
    // Never the engine destination or an escape for this probe; never for no rider or off-phase.
    assert(!provider->can_place(&rider, Destination::EngineDestination, 0));
    assert(!provider->can_place(&rider, Destination::Escape, 0));
    assert(!provider->can_place(nullptr, Destination::Nearby, 0));
    on_tick = false;
    assert(!provider->can_place(&rider, Destination::Nearby, 0));
    on_tick = true;
    inside_program = 1;
    assert(!provider->can_place(&rider, Destination::Nearby, 0));
    inside_program = 0;
    assert(!flight.ticket && moves == 0);
    // The look ahead leaves no search behind: the forced placement that follows starts its own.
    assert(provider->place(&rider, Destination::Nearby, 0, 9) == Place::Accepted);
    std::puts("PASS legacy nearby probe: ground beside the rider now, no move submitted, no engine destination");
}

int main() {
    data_dir = std::filesystem::temp_directory_path() / ("kiln-rider-recovery-provider-" + std::to_string(::getpid()));
    kiln_dir = data_dir / "game-kiln";
    std::filesystem::create_directories(data_dir);
    kw::rider_recovery_provider_ready();
    assert(provider && provider->place && provider->settled && provider->placement_refused &&
           provider->standing_here && provider->forget && provider->on_ground && provider->look);
    // kiln.internal.world.rides: nobody is expected until Kiln.Host says that a mod boards riders, and that holds for
    // the process, over a new server world too.
    assert(rides && rides->header.size == sizeof *rides && rides->header.version == KILN_WORLD_RIDES_INTERNAL_VERSION &&
           !kw::rider_recovery_riders_expected());
    rides->expect_riders();
    kw::rider_recovery_provider_stop();
    assert(kw::rider_recovery_riders_expected());
    kw::rider_recovery_provider_ready();
    assert(kw::rider_recovery_riders_expected());
    // The creature the rider got off reaches the standing checks and the body look, with whether it is in the air.
    {
        const KilnAttachmentKey key{16, 3, 11, 12}, mount{900, 4, 11, 0};
        const auto told = [&](bool in_air) {
            return kw::landing::last_left.creature.entity == mount.entity &&
                   kw::landing::last_left.creature.generation == mount.generation && kw::landing::last_left.in_air == in_air;
        };
        ++step;
        provider->standing_here(&key, &mount, true);
        assert(told(true));
        provider->on_ground(&key, &mount, false);
        assert(told(false));
        kw::landing::body_answer = kw::recover::Body::Stuck;
        assert(provider->look(&key, &mount, nullptr, 0) == kw::recover::Body::Stuck && told(true));
        for (const auto answer : {kw::recover::Body::Unknown, kw::recover::Body::Busy, kw::recover::Body::Clear}) {
            kw::landing::body_answer = answer;
            assert(provider->look(&key, &mount, nullptr, 0) == answer && kw::landing::last_others.empty());
        }
        assert(provider->look(nullptr, &mount, nullptr, 0) == kw::recover::Body::Unknown);
        const KilnAttachmentKey others[]{{17, 3, 11, 13}, {18, 3, 11, 14}};
        provider->look(&key, &mount, others, 2);
        assert(kw::landing::last_others == (std::vector<KilnEntity>{17, 18}));
        provider->look(&key, &mount, nullptr, 2);
        assert(kw::landing::last_others.empty());
        provider->forget(&key);
    }
    // Inside something under the creature they got off: the ways out start at that creature's feet, until one was taken.
    for (const bool under : {true, false}) {
        reset();
        const double y = under ? 52.0 : 50.0;
        kw::landing::start_answer = under;
        kw::landing::body_answer = kw::recover::Body::Stuck;
        assert(provider->look(&rider, &kNoCreature, nullptr, 0) == kw::recover::Body::Stuck);
        assert(provider->place(&rider, Destination::Nearby, 0, 9) == Place::Accepted);
        assert(last_submitted.has_start == under && last_submitted.feet[1] == kw::m_to_fixed(y));
        refuse_next = true, refusal = "PathBlocked";
        advance(), advance();
        assert(!moves && provider->placement_refused(&rider));
        assert(provider->place(&rider, Destination::Escape, 0, 9) == Place::Accepted);
        assert(last_submitted.has_start == under && last_submitted.base[1] == kw::m_to_fixed(y));
        advance(), advance();
        verify_answer = Verdict::Blocked;
        ++step;
        assert(moves == 1 && !provider->settled(&rider) && provider->placement_refused(&rider));
        assert(provider->place(&rider, Destination::Nearby, 0, 9) == Place::Accepted);
        assert(!last_submitted.has_start && last_submitted.feet[1] == kw::m_to_fixed(50.0));
        provider->forget(&rider);
    }
    reset();
    kw::landing::body_answer = kw::recover::Body::Clear;
    // on_ground is the game's own Grounded flag, read as is (no Kiln check of that ground).
    {
        const KilnAttachmentKey key{16, 3, 11, 12};
        kw::landing::grounded_answer = true;
        assert(provider->on_ground(&key, &kNoCreature, false));
        kw::landing::grounded_answer = false;
        assert(!provider->on_ground(&key, &kNoCreature, false) && !provider->on_ground(nullptr, &kNoCreature, false));
    }
    lab_admission_gating();
    carry_settings();
    player_admission();
    legacy_nearby_probe();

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

    // The core stops placing a rider (released where it is) with forget(): a move already submitted for it is abandoned, so its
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
            standing = provider->standing_here(&rider, &kNoCreature, false);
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
            standing = provider->standing_here(&rider, &kNoCreature, false);
            assert(!provider->settled(&rider));
            advance();
        }
        assert(standing && moves == 0 && !flight.ticket);
    }
    // A native verification the query budget holds back (the per-step budgets, the operator's strict Gate frame-read
    // budget answering FrameBudget, the scanner's entity limit: all read as a budget wait) neither fails the move nor
    // spends a rung, however long it lasts; the core's deadline bounds it. The move settles once the budget returns.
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
    // A clear volume still requires a stationary rider. Oscillation stays inside the
    // destination tolerance but should spend the same settle window as missing ground.
    for (auto verdict : {Verdict::Pending, Verdict::Clear}) {
        reset();
        assert(provider->place(&rider, Destination::Nearby, 0, 9) == Place::Accepted);
        advance();
        advance();
        verify_answer = verdict;
        bool refused = false;
        for (int i = 0; i < 200 && !refused; ++i) {
            verify_here = {100.0 + (i % 2) * 0.03, 50.0, 100.0};
            assert(!provider->settled(&rider));
            refused = provider->placement_refused(&rider);
            advance();
        }
        assert(refused && moves == 1);
    }
    // Dismounting mounts of varying collider reach: verify exact ring submitted (1.6 m, 2.8 m, and 4.0 m).
    auto run_ring = [](double blocker_radius, double expect_dx) {
        reset();
        mount_collider_radius = blocker_radius;
        Place p = Place::Pending;
        int steps = 0;
        for (; steps < 25 && p == Place::Pending; ++steps) {
            p = provider->place(&rider, Destination::Nearby, 0, 9);
            advance();
        }
        const double sx = static_cast<double>(last_submitted.feet[0]) / 4294967296.0;
        const double sz = static_cast<double>(last_submitted.feet[2]) / 4294967296.0;
        std::fprintf(stderr, "mount %.1f m collider nearby search: %s after %d steps at (%.2f, %.2f)\n",
                     blocker_radius, p == Place::Accepted ? "Accepted" : p == Place::Refused ? "Refused" : "Pending",
                     steps, sx, sz);
        assert(p == Place::Accepted && flight.ticket != 0);
        assert(std::abs((sx - 100.0) - expect_dx) < 1e-4 && std::abs(sz - 100.0) < 1e-4);
    };
    run_ring(0.5, 1.6);  // foot / own-column blocked -> inner 1.6 m ring
    run_ring(2.1, 2.8);  // Wolf (~2.0 m collider) -> mid 2.8 m ring
    run_ring(3.1, 4.0);  // SnowSabertooth (~3.0 m collider) -> outer 4.0 m ring
    std::puts("PASS nearby search selects exact 1.6 m, 2.8 m, and 4.0 m rings by mount collider reach");

    // F3: mid-start() RayBudget (Pending) must resume from the pending offset without recasting earlier offsets or
    // livelocking under a tight per-step ray budget (including 1 ray/step).
    {
        reset();
        // Inject Pending at ray #4 (offset 4) and ray #10 (offset 9) during start().
        grounds = {Verdict::Clear, Verdict::Clear, Verdict::Clear, Verdict::Clear, Verdict::Pending,
                   Verdict::Clear, Verdict::Clear, Verdict::Clear, Verdict::Clear, Verdict::Clear, Verdict::Pending};
        Place p = Place::Pending;
        int steps = 0;
        for (; steps < 10 && p == Place::Pending; ++steps) {
            p = provider->place(&rider, Destination::Nearby, 0, 9);
            advance();
        }
        std::fprintf(stderr, "mid-start RayBudget resume: %s after %d steps, %u ground rays\n",
                     p == Place::Accepted ? "Accepted" : p == Place::Refused ? "Refused" : "Pending", steps, ground_rays);
        assert(p == Place::Accepted && flight.ticket != 0);
        assert(ground_rays == kw::landing::nearby_offsets.size() + 2);

        // Extreme 1-ray-per-step budget: every second ray returns Pending -> completes without livelock or recasts.
        reset();
        for (size_t i = 0; i < kw::landing::nearby_offsets.size(); ++i) {
            grounds.push_back(Verdict::Clear);
            if (i + 1 < kw::landing::nearby_offsets.size()) grounds.push_back(Verdict::Pending);
        }
        p = Place::Pending;
        steps = 0;
        for (; steps < 30 && p == Place::Pending; ++steps) {
            p = provider->place(&rider, Destination::Nearby, 0, 9);
            advance();
        }
        std::fprintf(stderr, "1-ray/step start resume: %s after %d steps, %u ground rays\n",
                     p == Place::Accepted ? "Accepted" : p == Place::Refused ? "Refused" : "Pending", steps, ground_rays);
        assert(p == Place::Accepted && flight.ticket != 0);
        assert(ground_rays == kw::landing::nearby_offsets.size() * 2 - 1);
        std::puts("PASS start() resumes incrementally across RayBudget without recasting prior offsets");
    }

    // F1: PathBlocked on Nearby must NOT seed Escape's blocker behind a wall (Escape rises from rider's own column).
    {
        reset();
        check_answer = Verdict::Blocked;
        check_blocked_why = "PathBlocked";
        Place p = Place::Pending;
        for (int i = 0; i < 20 && p == Place::Pending; ++i) {
            p = provider->place(&rider, Destination::Nearby, 0, 9);
            advance();
        }
        assert(p == Place::Refused);
        check_answer = Verdict::Clear;
        voxel_support = false;
        p = Place::Pending;
        for (int i = 0; i < 10 && p == Place::Pending; ++i) {
            p = provider->place(&rider, Destination::Escape, 0, 9);
            advance();
        }
        assert(p == Place::Accepted);
        const double ex = static_cast<double>(last_submitted.feet[0]) / 4294967296.0;
        const double ez = static_cast<double>(last_submitted.feet[2]) / 4294967296.0;
        assert(std::abs(ex - 100.0) < 1e-4 && std::abs(ez - 100.0) < 1e-4);
        std::puts("PASS PathBlocked does not seed Escape blocker behind a wall");
    }

    // Only positive contacts can seed Escape. A lost guard or an unavailable service reports no blocker.
    for (const char* why : {"GuardMismatch", "ProtectionLost", "RayUnresolved", "StockMoveRefused", ""}) {
        reset();
        mount_collider_radius = 0.5;
        check_blocked_why = why;
        grounds.push_back(Verdict::Blocked); // no candidate at the rider's feet
        assert(provider->place(&rider, Destination::Nearby, 0, 9) == Place::Accepted);
        refuse_next = true;
        refusal = why;
        advance();
        advance();
        assert(provider->placement_refused(&rider));
        mount_collider_radius = 0;
        assert(provider->place(&rider, Destination::Escape, 0, 9) == Place::Accepted);
        assert(last_submitted.feet[0] == kw::m_to_fixed(100) && last_submitted.feet[2] == kw::m_to_fixed(100));
    }

    // No retry submission may start at the placement deadline.
    {
        reset();
        const auto since = static_cast<uint32_t>(step * 2);
        assert(provider->place(&rider, Destination::Nearby, since, 9) == Place::Accepted);
        refuse_next = true;
        refusal = "OriginBudget";
        advance();
        advance();
        step += kw::recover::DeadlineClocks / 2 - 2;
        assert(!provider->settled(&rider) && !flight.ticket);
        assert(provider->placement_refused(&rider));
    }

    // Final-revalidation PathBlocked refusal on Nearby must NOT seed Escape's blocker behind a wall.
    {
        reset();
        mount_collider_radius = 0.5;
        Place p = Place::Pending;
        for (int i = 0; i < 10 && p == Place::Pending; ++i) {
            p = provider->place(&rider, Destination::Nearby, 0, 9);
            advance();
        }
        assert(p == Place::Accepted && flight.ticket != 0);
        refuse_next = true;
        refusal = "PathBlocked";
        advance();
        advance();
        assert(provider->placement_refused(&rider));
        mount_collider_radius = 0.0;
        voxel_support = false;
        p = Place::Pending;
        for (int i = 0; i < 10 && p == Place::Pending; ++i) {
            p = provider->place(&rider, Destination::Escape, 0, 9);
            advance();
        }
        assert(p == Place::Accepted);
        const double ex = static_cast<double>(last_submitted.feet[0]) / 4294967296.0;
        const double ez = static_cast<double>(last_submitted.feet[2]) / 4294967296.0;
        assert(std::abs(ex - 100.0) < 1e-4 && std::abs(ez - 100.0) < 1e-4);
        std::puts("PASS final-revalidation PathBlocked does not seed Escape blocker behind a wall");
    }

    // Transient budget retry of a prop-supported Escape candidate must re-verify slab_support before resubmitting:
    // if the supporting prop disappeared in the meantime, retry fails instead of teleporting into thin air.
    {
        reset();
        voxel_support = false;
        slab = {Verdict::Clear};
        Place p = Place::Pending;
        for (int i = 0; i < 8 && p == Place::Pending; ++i) {
            p = provider->place(&rider, Destination::Escape, 0, 9);
            advance();
        }
        assert(p == Place::Accepted && flight.ticket != 0);
        refuse_next = true;
        refusal = "OriginBudget";
        advance();
        advance();
        assert(!flight.ticket && moves == 0);
        // Supporting prop disappeared before the retry runs.
        slab = {Verdict::Blocked};
        bool failed = false;
        for (int i = 0; i < 8 && !failed; ++i) {
            assert(!provider->settled(&rider));
            failed = provider->placement_refused(&rider);
            advance();
        }
        assert(failed && !flight.ticket && moves == 0);
        std::puts("PASS prop-supported retry re-verifies slab support before resubmitting");
    }

    // After placement stops, walking horizontally on level walkable ground counts as standing (standing_here),
    // while vertical lift/fall (e.g., shallow penetration lift) still prevents premature LateStanding.
    {
        reset();
        verify_answer = Verdict::Clear;
        verify_here = {100.0, 50.0, 100.0};
        bool standing = false;
        for (int i = 0; i < 6 && !standing; ++i) {
            verify_here.x += 0.10;  // walking horizontally at 6 m/s
            standing = provider->standing_here(&rider, &kNoCreature, false);
            advance();
        }
        assert(standing);

        reset();
        verify_answer = Verdict::Clear;
        verify_here = {100.0, 50.0, 100.0};
        standing = false;
        for (int i = 0; i < 10 && !standing; ++i) {
            verify_here.y += 0.02;  // stock resolver lifting out of a prop
            standing = provider->standing_here(&rider, &kNoCreature, false);
            advance();
        }
        assert(!standing);

        // Walking downhill at > kStill/step (e.g. 15 deg hill at 5 m/s -> 2.2 cm/step) does not prematurely trigger
        // LateStanding, and pausing for 5 ticks (~0.1 s) immediately resolves standing_here().
        reset();
        verify_answer = Verdict::Clear;
        verify_here = {100.0, 50.0, 100.0};
        standing = false;
        for (int i = 0; i < 8; ++i) {
            verify_here.x += 0.08;
            verify_here.y -= 0.022;
            standing = provider->standing_here(&rider, &kNoCreature, false);
            assert(!standing);
            advance();
        }
        for (int i = 0; i < 6 && !standing; ++i) {
            standing = provider->standing_here(&rider, &kNoCreature, false);
            advance();
        }
        assert(standing);

        // A transient OriginBudget wait during horizontal walking preserves here_clears; NaN y resets clears.
        reset();
        verify_answer = Verdict::Clear;
        verify_here = {100.0, 50.0, 100.0};
        for (int i = 0; i < 3; ++i) {
            verify_here.x += 0.10;
            assert(!provider->standing_here(&rider, &kNoCreature, false));
            advance();
        }
        verify_answer = Verdict::Pending;
        verify_why = "OriginBudget";
        assert(!provider->standing_here(&rider, &kNoCreature, false));
        advance();
        verify_answer = Verdict::Clear;
        verify_here.x += 0.10;
        assert(!provider->standing_here(&rider, &kNoCreature, false));  // 4th clear
        advance();
        verify_here.x += 0.10;
        assert(provider->standing_here(&rider, &kNoCreature, false));   // 5th clear -> LateStanding

        reset();
        verify_answer = Verdict::Clear;
        verify_here = {100.0, std::numeric_limits<double>::quiet_NaN(), 100.0};
        for (int i = 0; i < 8; ++i) {
            assert(!provider->standing_here(&rider, &kNoCreature, false));
            advance();
        }
        std::puts("PASS standing_here accepts horizontal walking while still rejecting vertical resolver lift");
    }

    std::puts("PASS rider recovery provider: late slab answers recheck; forget abandons a move in flight");
    std::error_code ec;
    std::filesystem::remove_all(data_dir, ec);
}
