// SPDX-License-Identifier: MIT
// gate: binder frame (kiln.world: the drawn attitude of the mount a player rides themselves, right after render_transform)
// The game's side of flight_lead.h. Runs only in the rider's own game and only while the server says that a ride has a lead.
//
// In client Pre (main thread) the rider's own ClientPlayerInput is read: the record that goes to the server. In every frame
// render_transform writes where the mount is drawn, from what the server sent. Right after it the row of that one mount is
// turned a little further. What comes later in the frame takes it from there: the creature's animation, its rider, held items.
// The next frame's row is worked out by the game from the server's data only, never from this one, so nothing adds up.
//
// kiln.camera asks for the pose without the lead (Table::without): the horizon stays level and its lag knows only the server's
// flight. The game's own camera takes the yaw of its rider at most, and a bank or a nose doesn't change that.
#include "flight_lead_view.h"

#include <atomic>
#include <chrono>
#include <cstddef>
#include <iterator>
#include <mutex>
#include <string>
#include <string_view>
#include <vector>

#include "client_attachment_slots_math.h"
#include "game_functions/world.g.h"
#include "services/kiln_client.h"
#include "world_internal.h"
#include "wraps.h"

namespace kw::flight_lead {
namespace {

namespace gf = kiln::gate::functions;

constexpr double kForgotten = 5;       // the server says it again every two seconds
constexpr double kUndrawn = 1;         // a mount that isn't drawn any more has nothing to ease
constexpr double kStageStays = 2;      // a held lead's stages stay this long, so that a hit doesn't take them out and in
constexpr double kServerStep = 1.0 / 30;
constexpr double kHermiteBehind = 2 * kServerStep, kLerpBehind = kServerStep;  // docs/re/mounts.md: what the game draws is this old
constexpr double kRiderReach = 30;     // metres; further away the rider doesn't hang on this mount
constexpr size_t kMost = 4;            // the mount, and one or two left behind that still ease

double steady() {
    return std::chrono::duration<double>(std::chrono::steady_clock::now().time_since_epoch()).count();
}

struct Stage {
    const char* program;
    KilnHandle wrap = 0;
    std::atomic<int32_t> slot{-1};  // RenderTransform among its write names
};
Stage g_stages[] = {{"render_transform"}, {"render_transform_with_teleport"}};

struct Fields {
    uint32_t input_size = 0, stick = 0, view = 0;
    uint32_t input_hash = 0, attachment_hash = 0, hermite_hash = 0;
    uint32_t transform_size = 0;
};
Fields g_fields;

struct One {
    uint32_t rider = 0, body = 0;
    What what = kOver;
    double told = 0, round_trip = -1;
    bool attached = false, hermite = true;
    double drawn = 0, rested = 0;  // when it was drawn last, and since when nothing is left to ease
    Lead lead;
};

std::mutex g_mutex;             // g_ones, g_input
std::vector<One> g_ones;
Input g_input;
std::atomic<uint32_t> g_bodies[kMost]{};  // what the stages look for, without the lock
std::atomic<bool> g_any{false};
std::atomic<bool> g_faulted{false};
bool g_usable = false, g_published = false;
std::atomic<bool> g_failed{false};        // until the next client world
std::atomic<bool> g_wide_warned{false};   // once per client world for soft-limit lead hints
int g_told_log = 0;
constexpr int kTold = 8;                  // leads in kiln.log at Info in this client world; later ones are Debug
const KilnClientApi* g_client = nullptr;

void fail(const char* why) {
    if (g_failed.exchange(true)) return;
    KW_W("flight_lead: off (%s). A mount is drawn as the server sends it", why);
}

bool usable() { return g_usable && !g_failed.load(std::memory_order_acquire) && !g_faulted.load(std::memory_order_acquire); }

void bodies() {  // under g_mutex
    for (size_t i = 0; i < kMost; ++i)
        g_bodies[i].store(i < g_ones.size() ? g_ones[i].body : 0, std::memory_order_release);
    g_any.store(!g_ones.empty(), std::memory_order_release);
}

bool float_lanes(const KilnTypesApi* types, const aitarget::reflect::Type& type, std::string_view lanes) {
    using namespace aitarget::reflect;
    if (!type.handle || type.info.kind != KILN_TYPE_STRUCT || type.info.type_size != lanes.size() * 4) return false;
    for (size_t i = 0; i < lanes.size(); ++i) {
        Type lane;
        size_t at = 0;
        if (!field(types, type, lanes.substr(i, 1), &at, &lane) || at != i * 4 || !scalar(types, lane, KILN_TYPE_F32, 4))
            return false;
    }
    return true;
}

// Everything by name from the game's own reflection. Anything else than expected: off.
bool read_fields(const KilnTypesApi* types, Fields* out, std::string* why) {
    using namespace aitarget::reflect;
    client_attachment_slots::SlotComponentLayout transform{};
    if (!client_attachment_slots::read_layout(types, &transform, why)) return false;
    const auto no = [&](const char* what) {
        *why = what;
        return false;
    };
    // Pose is copied in one piece.
    if (transform.rt_pos_offset[0] != offsetof(Pose, at) || transform.rt_pos_offset[1] != offsetof(Pose, at) + 8 ||
        transform.rt_pos_offset[2] != offsetof(Pose, at) + 16 || transform.rt_quat_offset != offsetof(Pose, turn))
        return no("RenderTransform doesn't begin with a position and an orientation");
    const Type input = named(types, "keen::ecs::ClientPlayerInput");
    Type data, camera, view, stick, attachment, parent;
    size_t data_at = 0, camera_at = 0, view_at = 0, stick_at = 0, parent_at = 0;
    if (!input.handle || !field(types, input, "data", &data_at, &data) || !field(types, data, "camera", &camera_at, &camera) ||
        !field(types, camera, "orientation", &view_at, &view) || !float_lanes(types, view, "xyzw") ||
        !field(types, data, "movementStick", &stick_at, &stick) || !float_lanes(types, stick, "xy"))
        return no("ClientPlayerInput has no view and stick where Kiln looks for them");
    Fields f;
    f.input_size = input.info.type_size;
    f.view = static_cast<uint32_t>(data_at + camera_at + view_at);
    f.stick = static_cast<uint32_t>(data_at + stick_at);
    if (f.view + sizeof(float[4]) > f.input_size || f.stick + sizeof(float[2]) > f.input_size)
        return no("ClientPlayerInput's view or stick lies outside of it");
    attachment = named(types, "keen::ecs::EntityAttachment");
    if (!attachment.handle || !field(types, attachment, "attachedToEntityId", &parent_at, &parent) || parent_at != 0 ||
        !scalar(types, parent, KILN_TYPE_U32, 4))
        return no("EntityAttachment doesn't begin with the entity it hangs on");
    f.input_hash = component_hash("ClientPlayerInput");
    f.attachment_hash = component_hash("EntityAttachment");
    f.hermite_hash = component_hash("HermiteInterpolation");
    f.transform_size = transform.render_transform_size;
    *out = f;
    return true;
}

// False: the call failed. An entity without the component is an empty slice.
bool component(uintptr_t world, uint32_t hash, uint32_t entity, Slice* out) {
    *out = Slice{};
    return gf::world::getComponent::call(g_owner, out, reinterpret_cast<void*>(world), hash, entity).ok();
}

Input read_input(uintptr_t world, uint32_t player) {
    Slice s{};
    float stick[2], view[4];
    if (!component(world, g_fields.input_hash, player, &s)) {
        g_faulted.store(true, std::memory_order_release);
        return {};
    }
    if (!s.ptr || s.size != g_fields.input_size) return {};
    const auto* at = static_cast<const uint8_t*>(s.ptr);
    if (!seh_copy(stick, at + g_fields.stick, sizeof stick) || !seh_copy(view, at + g_fields.view, sizeof view)) {
        g_faulted.store(true, std::memory_order_release);
        return {};
    }
    return input_of(stick, view);
}

uint32_t parent_of(uintptr_t world, uint32_t rider) {
    Slice s{};
    uint32_t parent = 0;
    if (!component(world, g_fields.attachment_hash, rider, &s) || (s.ptr && s.size >= 4 && !seh_copy(&parent, s.ptr, sizeof parent))) {
        g_faulted.store(true, std::memory_order_release);
        return 0;
    }
    return parent;
}

bool counts(const One& one, double now) {
    return one.what == kLeads && one.attached && now - one.told < kForgotten && asks(one.lead.hint());
}

struct Row {
    KilnGameSlice* slice;
    int32_t slot;
    size_t left;  // mounts still to be found in this slice
};

uint32_t KILN_CALL draw_row(uint64_t* iter, uint32_t, KilnEntity entity, void* user) {
    auto& row = *static_cast<Row*>(user);
    bool ours = false;
    for (const auto& body : g_bodies) ours |= entity && body.load(std::memory_order_acquire) == entity;
    if (!ours) return 0;
    uint32_t size = 0;
    uint8_t writable = 0;
    void* place = game_slice_slot(row.slice, iter, KILN_GAME_LIST_WRITE, row.slot, &size, &writable);
    if (place && writable && size == g_fields.transform_size) {
        Pose sent{}, drawn{};
        bool changed = false;
        if (!seh_copy(&sent, place, sizeof sent)) {
            g_faulted.store(true, std::memory_order_release);
            return 1;
        }
        {
            std::lock_guard lock(g_mutex);
            for (One& one : g_ones) {
                if (one.body != entity) continue;
                const double now = clock();
                const double behind = one.hermite ? kHermiteBehind : kLerpBehind;
                one.lead.draw(sent, g_input, counts(one, now), std::max(0.0, one.round_trip) + kServerStep + behind, now, &drawn);
                one.drawn = now;
                changed = std::memcmp(&sent, &drawn, sizeof sent) != 0;
                break;
            }
        }
        if (changed && !seh_copy(place, &drawn, sizeof drawn)) {
            g_faulted.store(true, std::memory_order_release);
            return 1;
        }
    }
    return --row.left ? 0 : 1;
}

// A worker, right after the game wrote this slice's rows.
void KILN_CALL after_render_transform(KilnGameSlice* slice, void* user) {
    const int32_t slot = static_cast<const Stage*>(user)->slot.load(std::memory_order_acquire);
    if (!slice || slice->world_kind != KILN_WORLD_CLIENT || !slice->count || !slice->entity_ids || slot < 0 ||
        !g_any.load(std::memory_order_acquire) || g_faulted.load(std::memory_order_acquire))
        return;
    size_t found = 0;
    const auto* id = reinterpret_cast<const uint8_t*>(slice->entity_ids);
    for (uint32_t i = 0; i < slice->count; ++i, id += slice->entity_stride) {
        uint32_t entity = 0;
        std::memcpy(&entity, id, sizeof entity);
        for (const auto& body : g_bodies) found += entity && body.load(std::memory_order_acquire) == entity;
    }
    if (!found) return;
    // The client's world only, not a prediction of it.
    const uintptr_t world = g_api->world(KILN_WORLD_CLIENT);
    const auto* ctx = reinterpret_cast<const ProgramCtx*>(slice->program_ctx);
    uintptr_t storage = 0;
    if (!world || !ctx || !ctx->job || !seh_copy(&storage, ctx->job, sizeof storage) || storage != storage_of(world)) return;
    Row row{slice, slot, found};
    game_slice_iterate(slice, &draw_row, &row);
}

void take_out() {
    for (Stage& stage : g_stages) {
        stage.slot.store(-1, std::memory_order_release);
        if (stage.wrap) game_program_unwrap(std::exchange(stage.wrap, 0));
    }
}

bool stands(const Stage& stage) {
    KilnGameWrapInfo info{};
    info.size = sizeof info;
    return game_wrap_info(stage.wrap, &info) == KILN_OK && info.state != KILN_WRAP_REFUSED && info.state != KILN_WRAP_REMOVED &&
           info.disabled == KILN_WRAP_OK;
}

// True: one of them is new.
bool put_in() {
    bool fresh = false;
    for (Stage& stage : g_stages) {
        if (stage.wrap) {
            if (stands(stage)) continue;
            fail("its stage in the frame was refused or stopped");
            return false;
        }
        const int32_t program = game_program_find(KILN_WORLD_CLIENT, kstr(stage.program));
        if (program < 0) {
            if (&stage != &g_stages[0]) continue;  // mounts go through the first one
            if (game_programs_has_directory(KILN_WORLD_CLIENT)) fail("the game has no program render_transform");
            return fresh;
        }
        KilnStr names[32]{};
        const int32_t count = std::min(game_program_list(KILN_WORLD_CLIENT, program, KILN_GAME_LIST_WRITE, names, 32), 32);
        int32_t slot = -1;
        for (int32_t i = 0; i < count && slot < 0; ++i)
            if (sv(names[i]) == "RenderTransform" || sv(names[i]) == "keen::ecs::RenderTransform") slot = i;
        if (slot < 0) {
            fail("render_transform doesn't write RenderTransform");
            return fresh;
        }
        KilnHandle wrap = 0;
        if (game_program_wrap(g_owner, KILN_WORLD_CLIENT, program, KILN_WRAP_AFTER, 0, &after_render_transform, &stage, &wrap) != KILN_OK) {
            fail("its stage in the frame was refused");
            return fresh;
        }
        stage.wrap = wrap;
        stage.slot.store(slot, std::memory_order_release);
        fresh = true;
    }
    return fresh;
}

void say(const One& one) {
    const Seen& seen = one.lead.seen();
    if (!seen.frames) return;
    logf(g_told_log++ < kTold ? KILN_LOG_INFO : KILN_LOG_DEBUG,
         "flight_lead: leaned mount %u ahead of the server for its rider %u: %u frames in %.1f s, at most %.1f degrees of bank, %.1f "
         "of nose, %.1f of turn, %.2f from one frame to the next; an answer took %.0f ms", one.body, one.rider, seen.frames,
         seen.seconds, seen.bank, seen.nose, seen.turn, seen.step, seen.delay * 1000);
}

void clear() {
    std::lock_guard lock(g_mutex);
    g_ones.clear();
    g_input = {};
    bodies();
}

// ---- the table ----

KilnResult KILN_CALL tell(uint32_t rider, uint32_t body, uint32_t what, const Hint* hint, float round_trip) {
    if (!rider || !body || what > kLeads || (what == kLeads && (!hint || !sound(*hint)))) return KILN_ERR_INVALID_ARGUMENT;
    if (!usable()) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mutex);
    auto one = std::find_if(g_ones.begin(), g_ones.end(), [&](const One& o) { return o.rider == rider && o.body == body; });
    if (one == g_ones.end()) {
        if (what == kOver) return KILN_OK;
        if (g_ones.size() >= kMost) return KILN_ERR_UNAVAILABLE;
        g_ones.emplace_back();
        one = g_ones.end() - 1;
        one->rider = rider, one->body = body;
        one->drawn = one->rested = clock();
        bodies();
    }
    one->what = static_cast<What>(what);
    one->told = clock();
    one->round_trip = std::isfinite(round_trip) && round_trip >= 0 ? round_trip : -1;
    if (what == kLeads) {
        if (asks(*hint) && outside_tested(*hint) && !g_wide_warned.exchange(true, std::memory_order_relaxed))
            KW_W("flight_lead: hint values exceed the tested ranges (angles 0..90/180 deg, ViewForFullBank 0.1..180 deg, Answer <= 5 s, Pivot +-100 m, Ease 0.1..10 s); applying as asked (Ease < 0.1 s counts as 0.1 s)");
        one->lead.hint(*hint);  // a held one is eased out with the numbers it has
    }
    return KILN_OK;
}

KilnResult KILN_CALL read(Reading* out) {
    if (!out || out->size < sizeof(Reading)) return KILN_ERR_INVALID_ARGUMENT;
    *out = Reading{};
    out->size = sizeof(Reading);
    if (!usable()) {
        out->state = kUnavailable;
        return KILN_OK;
    }
    if (!g_any.load(std::memory_order_acquire)) return KILN_OK;
    std::lock_guard lock(g_mutex);
    const double now = clock();
    const One* shown = nullptr;
    for (const One& one : g_ones)
        if (!shown || (one.attached && !shown->attached)) shown = &one;
    if (!shown) return KILN_OK;
    const bool told = shown->what != kOver && now - shown->told < kForgotten;
    out->state = !told ? kNone : !counts(*shown, now) ? kWaits : g_input.known ? kOn : kNoInput;
    out->rider = shown->rider, out->body = shown->body;
    if (now - shown->drawn < kUndrawn) {
        const Added& by = shown->lead.added();
        out->bank = static_cast<float>(by.bank), out->nose = static_cast<float>(by.nose), out->turn = static_cast<float>(by.turn);
        out->delay = static_cast<float>(shown->lead.delay());
    }
    return KILN_OK;
}

uint32_t KILN_CALL without_lead(uint32_t entity, Pose* pose) {
    if (!pose || !entity || !g_any.load(std::memory_order_acquire)) return 0;
    std::lock_guard lock(g_mutex);
    for (const One& one : g_ones) {
        const Pose &drawn = one.lead.drawn(), &sent = one.lead.sent();
        if ((one.body != entity && !(one.rider == entity && one.attached)) || std::memcmp(&drawn, &sent, sizeof drawn) == 0) continue;
        if (one.body == entity) {
            if (std::memcmp(pose, &drawn, sizeof drawn) != 0) return 0;  // no longer the one drawn here
            *pose = sent;
            return 1;
        }
        double away = 0;
        for (int i = 0; i < 3; ++i) away = std::max(away, std::abs(double(pose->at[i]) - double(drawn.at[i])) / kMetre);
        if (away > kRiderReach) return 0;
        *pose = without(*pose, drawn, sent);
        return 1;
    }
    return 0;
}

constexpr Table g_table{{sizeof(Table), 1}, &tell, &read, &without_lead};

}  // namespace

double (*clock)() = &steady;

void ready() {
    shutdown();
    g_usable = false;
    g_failed.store(false);
    if (!g_api || g_api->size < offsetof(KilnApi, session) + sizeof(void*) || g_api->side() != KILN_SIDE_CLIENT) return;
    if (!g_published) g_published = g_api->register_service && g_api->register_service(g_owner, kstr(kService), &g_table) == KILN_OK;
    g_client = static_cast<const KilnClientApi*>(g_api->service(kstr(KILN_CLIENT_SERVICE), KILN_CLIENT_VERSION));
    std::string why;
    if (!g_published) return fail("its table could not be published");
    if (!F.programs || !gf::world::getComponent::is_resolved() || L.world_storage < 0 || !g_api->feature(kstr("world.lifecycle")) ||
        !g_client || !g_client->state)
        return fail("world.programs, world.getComponent, world.lifecycle or kiln.client is missing");
    if (!read_fields(program_types(), &g_fields, &why)) return fail(why.c_str());
    g_usable = true;
}

bool pre() {
    if (!g_usable) return false;
    if (g_faulted.load(std::memory_order_acquire)) fail("a fault while reading the rider's input or drawing the mount");
    if (!usable()) {
        clear();
        take_out();
        return false;
    }
    if (!g_any.load(std::memory_order_acquire)) {
        take_out();
        return false;
    }
    const uintptr_t world = g_api->world(KILN_WORLD_CLIENT);
    if (!world || !game_world_session(KILN_WORLD_CLIENT)) return false;
    KilnClientState client{};
    client.size = sizeof client;
    const uint32_t player = g_client->state(&client) == KILN_OK && (client.flags & KILN_CLIENT_LOCAL_PLAYER) ? client.local_player : 0;
    const Input input = player ? read_input(world, player) : Input{};
    const uint32_t mount = player ? parent_of(world, player) : 0;
    // How the game smooths this mount, asked without the lock.
    bool smoothed = true;
    if (mount) {
        Slice s{};
        if (!component(world, g_fields.hermite_hash, mount, &s)) g_faulted.store(true, std::memory_order_release);
        smoothed = s.ptr != nullptr;
    }
    const double now = clock();
    bool wanted = false;
    {
        std::lock_guard lock(g_mutex);
        g_input = input;
        for (size_t i = 0; i < g_ones.size();) {
            One& one = g_ones[i];
            one.attached = one.rider == player && mount && one.body == mount;
            if (one.attached) one.hermite = smoothed;
            const bool on = counts(one, now), still = one.lead.rests() || now - one.drawn > kUndrawn;
            if (on || !still) one.rested = now;
            // On a mount that isn't the rider's yet (the ride's first steps) it waits for the next word of the server.
            if (still && (one.what == kOver || now - one.told >= kForgotten)) {
                say(one);
                g_ones.erase(g_ones.begin() + static_cast<ptrdiff_t>(i));
                continue;
            }
            wanted |= on || !still || now - one.rested < kStageStays;
            ++i;
        }
        bodies();
    }
    if (wanted) {
        const bool fresh = put_in();
        if (usable()) return fresh;
        clear();
    }
    take_out();
    return false;
}

void world_event(const KilnWorldEvent* event) {
    if (!event || event->kind != KILN_WORLD_CLIENT || (event->event != KILN_WORLD_STOPPING && event->event != KILN_WORLD_STARTED)) return;
    clear();
    for (Stage& stage : g_stages) stage.slot.store(-1, std::memory_order_release);
    g_told_log = 0;
    g_wide_warned.store(false, std::memory_order_relaxed);
    if (event->event != KILN_WORLD_STARTED) return;
    take_out();
    g_faulted.store(false, std::memory_order_release);
    if (g_usable) g_failed.store(false);
}

void shutdown() {
    clear();
    take_out();
}

}  // namespace kw::flight_lead
