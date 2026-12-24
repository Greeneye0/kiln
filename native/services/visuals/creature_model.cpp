// SPDX-License-Identifier: MIT
// gate: binder visuals (kiln.visuals creature models: one tap on dynamic_render_model and the engine's own model take and give-back)
// gate: raw-function visuals/ModelChanged (a jump target inside the program, not a function; every game call goes through kiln.gate.functions)
// Which model a living creature is drawn with (KilnVisualsApi.creature_models). The rows and the change itself are in
// creature_model_core.h; here is the game: the tap, the fields it reads and the checks on a row. The dedicated server
// has no model on its creatures and draws nothing, so there the rows are only accepted.

#include "creature_model.h"

#include <windows.h>

#include <atomic>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <mutex>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

#include "creature_model_core.h"
#include "game_functions/render.g.h"
#include "game_functions/visuals.g.h"
#include "game_functions/world.g.h"
#include "model_ref.h"
#include "seh.h"
#include "services/kiln_world.h"
#include "../owner_retire.h"

namespace gf = kiln::gate::functions;

namespace kcm {
namespace {

using Tap = gf::visuals::dynamicRenderModel::tap_creatureModel;
constexpr const char* kCap = "visuals.creature_model";
constexpr uintptr_t kMinUser = 0x10000;  // kiln-game-value: not a game value: Win64 null-guard page floor

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
CurrentEntity g_current = nullptr;
const KilnCapsApi* g_caps = nullptr;
const KilnWorldApi* g_world = nullptr;

// Offsets from sigdb (features visuals.creature_model and visuals.creature_model_loading).
struct Offsets {
    uint32_t component, scene_frame, instance_model, model_guid, model_ready, renderer, models;
    uint32_t model_mesh, meshes, stride, entries, generation, loads, waiting, error;
} g_off;
bool g_server = false;
bool g_can_wait = false;
uintptr_t g_model_changed = 0;
std::atomic<bool> g_ready{false};
std::atomic<bool> g_faulted{false};
// A player's game: after on_ready the row still changes, with a fault and with world.ecs_read (creatures_update).
std::mutex g_state_mu;
bool g_set_up = false;    // creatures_ready found everything that cannot change later
uint64_t g_decision = 0;  // + 1 for every decision, so a report that was overtaken is made again

Table& g_table = *new Table();  // never destroyed: the program's threads may outlive the plugin's statics

std::mutex g_hook_mu;
gf::Subscription g_hook;
std::chrono::steady_clock::time_point g_hook_again{};  // not tried before this; g_hook_mu
uint32_t g_hook_refused = 0;
bool g_hook_posted = false;  // hook_again waits for the client world's next step; g_hook_mu

KilnStr ks(const char* s) { return KilnStr{s, s ? std::strlen(s) : 0}; }

void logf(int level, const char* fmt, ...) {
    if (!g_api || !g_api->log) return;
    char buf[384];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n > 0) g_api->log(g_owner, level, ks(buf));
}

void report(uint32_t state, uint32_t reason, const char* text) {
    if (g_caps && g_caps->report) g_caps->report(g_owner, ks(kCap), state, reason, ks(text));
}

template <class T>
bool read(uintptr_t at, T* out) {
    return at >= kMinUser && kvis::seh::copy_in(at, out, sizeof *out);
}
uintptr_t pointer(uintptr_t at) {
    uintptr_t p = 0;
    return read(at, &p) && p >= kMinUser ? p : 0;
}

bool client_entity(uint32_t entity, KilnObjectRef* ref, KilnResult* why) {
    const uint64_t session = g_world->game_world_session(KILN_WORLD_CLIENT);
    if (!session) return false;
    *ref = {};
    ref->size = sizeof *ref;
    *why = g_world->entity_open(g_owner, g_owner, KILN_WORLD_CLIENT, session, entity, ref);
    return *why == KILN_OK;
}

// The game, as the tap sees it. Every method is called from inside dynamic_render_model's pass.
struct Game {
    bool current(void* context, uint32_t* id) { return g_current(context, id, nullptr); }
    bool template_matches(uint32_t entity, const Guid& templ) {
        KilnObjectRef ref{};
        KilnResult why = KILN_OK;
        uint8_t guid[16];
        return client_entity(entity, &ref, &why) && g_world->ecs_template_uuid(g_owner, &ref, guid) == KILN_OK &&
               Guid::of(guid) == templ;
    }
    // Nothing has the id any more, or another creature does.
    bool gone(uint32_t entity, const Guid& templ) {
        KilnObjectRef ref{};
        KilnResult why = KILN_OK;
        if (!client_entity(entity, &ref, &why)) return why == KILN_ERR_NOT_FOUND;
        uint8_t guid[16];
        return g_world->ecs_template_uuid(g_owner, &ref, guid) == KILN_OK && !(Guid::of(guid) == templ);
    }
    // [rsp + drm.component] points to the creature's ModelComponent: the render instance's handle is its first field.
    bool handle(void* stack, uint32_t* out) {
        const uintptr_t component = pointer(reinterpret_cast<uintptr_t>(stack) + g_off.component);
        return component && read(component, out);
    }
    // [rbp - n] is the program's RenderScene; the model manager hangs off the scene renderer and lives with the game.
    uintptr_t renderer(void* frame) {
        const uintptr_t scene = pointer(reinterpret_cast<uintptr_t>(frame) + static_cast<int8_t>(g_off.scene_frame));
        return scene ? pointer(scene + g_off.renderer) : 0;
    }
    void* models(void* frame) {
        const uintptr_t r = renderer(frame);
        return r ? reinterpret_cast<void*>(pointer(r + g_off.models)) : nullptr;
    }
    bool drawn(void* frame, uint32_t h, void** model, Guid* guid) {
        const uintptr_t r = renderer(frame);
        if (!r) return false;
        const auto found = gf::render::outlineInstance::call(g_owner, reinterpret_cast<void*>(r), h, true);
        if (!found.ok() || !found.value) return false;
        const uintptr_t m = pointer(reinterpret_cast<uintptr_t>(found.value) + g_off.instance_model);
        uint8_t bytes[16];
        if (!m || !kvis::seh::copy_in(m + g_off.model_guid, bytes, sizeof bytes)) return false;
        *model = reinterpret_cast<void*>(m);
        *guid = Guid::of(bytes);
        return true;
    }
    bool can_wait() { return g_can_wait; }
    // The same tests the mesh loader's upload loop makes before it takes an entry: no load running, no error and not
    // in its waiting set. A model the game doesn't know is never set up.
    bool ready(void* models, void* model, bool* failed) {
        *failed = false;
        if (!g_can_wait) return true;
        const auto m = reinterpret_cast<uintptr_t>(model);
        uint8_t set_up = 0;
        uint32_t mesh = 0;
        if (!read(m + g_off.model_ready, &set_up) || set_up != 1 || !read(m + g_off.model_mesh, &mesh)) return false;
        if (!mesh) return true;  // no mesh of its own: nothing to wait for
        const uintptr_t loader = pointer(reinterpret_cast<uintptr_t>(models) + g_off.meshes);
        const uintptr_t entries = loader ? pointer(loader + g_off.entries) : 0;
        const uint32_t index = mesh & 0xffffu;
        if (!entries) return false;
        const uintptr_t entry = entries + static_cast<uintptr_t>(index) * g_off.stride;
        uint8_t generation = 0, loads = 0, error = 0;
        if (!read(entry + g_off.generation, &generation) || generation != (mesh >> 16) ||
            !read(entry + g_off.loads, &loads) || !read(entry + g_off.error, &error))
            return false;
        if (error) {
            *failed = true;
            return false;
        }
        const uintptr_t waiting = pointer(loader + g_off.waiting);
        uint64_t word = 0;
        if (!waiting || !read(waiting + (index >> 6) * sizeof word, &word)) return false;
        return !loads && !(word >> (index & 63) & 1);
    }
    void* acquire(void* models, const Guid& guid) {
        uint8_t bytes[16];
        guid.put(bytes);
        const auto taken = gf::visuals::acquireModel::call(g_owner, models, bytes);
        return taken.ok() ? taken.value : nullptr;
    }
    void release(void* models, void* model) {
        if (!gf::visuals::releaseModel::call(g_owner, models, model).ok())
            logf(KILN_LOG_WARN, "creature model: the game did not take a model back");
    }
    void* model_changed() { return reinterpret_cast<void*>(g_model_changed); }
};
Game g_game;

void on_draw(Tap::ModifyEvent& event) { g_table.apply(event, g_game); }

void disabled(KilnHandle) {
    {
        std::lock_guard lock(g_state_mu);
        g_faulted.store(true, std::memory_order_release);
        g_ready.store(false, std::memory_order_release);
        ++g_decision;
    }
    g_table.clear();
    report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "the creature model hook could not run");
}

void KILN_CALL hook_again(void*);

// The hook is set exactly while the table has something to do. Never called from inside the tap.
// KILN_HOOKS_ERR_UNCHECKED: not now (a thread of the game stood in the bytes to replace, or could not be checked, and
// nothing was written). The rows stay, and the client world's steps try again whether anybody asks or not.
KilnResult sync_hook() {
    std::lock_guard lock(g_hook_mu);
    if (!g_table.wanted() || g_faulted.load(std::memory_order_acquire)) {
        g_hook.reset();
        return KILN_OK;
    }
    constexpr auto kNotNow = static_cast<KilnResult>(KILN_HOOKS_ERR_UNCHECKED);
    if (g_hook) return KILN_OK;
    if (!g_ready.load(std::memory_order_acquire)) return kNotNow;  // off or unloading: no new hook
    const auto now = std::chrono::steady_clock::now();
    KilnResult rc = kNotNow;
    if (now >= g_hook_again) {
        g_hook = Tap::modify<&on_draw>(g_owner, 0, 0, "visuals/CreatureModelDraw", &disabled);
        if (g_hook) {
            g_hook_refused = 0;  // the next install starts over with short waits
            return KILN_OK;
        }
        rc = g_hook.status();
        if (rc != kNotNow) return rc == KILN_OK ? static_cast<KilnResult>(KILN_ERR_UNAVAILABLE) : rc;
        // every try stops the game's other threads for its check: a few a second, then seldom
        ++g_hook_refused;
        g_hook_again = now + (g_hook_refused < 20 ? std::chrono::milliseconds(250) : std::chrono::milliseconds(5000));
        if (g_hook_refused == 1 || g_hook_refused == 20)
            logf(KILN_LOG_WARN, "creature model: the drawing hook was refused %u time(s) (a game thread could not be checked); "
                                "tried again", g_hook_refused);
    }
    if (!g_hook_posted && g_api->post_world)
        g_hook_posted = g_api->post_world(g_owner, KILN_WORLD_CLIENT, &hook_again, nullptr) == KILN_OK;
    return rc;
}

// The hook after the table changed, or tried again. False: a refusal that is not "not now", at whichever try. That is a
// fault: creature models are off for the session and nothing tries again.
bool follow_table() {
    const KilnResult rc = sync_hook();
    if (rc == KILN_OK || rc == static_cast<KilnResult>(KILN_HOOKS_ERR_UNCHECKED)) return true;
    disabled(0);
    return false;
}

// The client world's thread, before its step: the thread that draws is not in the program then.
void KILN_CALL hook_again(void*) {
    {
        std::lock_guard lock(g_hook_mu);
        g_hook_posted = false;
    }
    (void)follow_table();
}

bool tick_thread() { return kmr::mods_world(g_api) != KILN_WORLD_KINDS; }

// Why a creature whose own model is `own` could not wear `model`; kNone also when this game can't tell.
uint32_t refusal(const uint8_t own[16], const uint8_t model[16]) {
    uint8_t mine[16], theirs[16];
    const KilnResult want = kmr::skeleton(model, theirs);
    if (want == KILN_ERR_NOT_FOUND) return kUnknownModel;
    if (want != KILN_OK || kmr::skeleton(own, mine) != KILN_OK) return kNone;
    return std::memcmp(mine, theirs, 16) ? kSkeleton : kNone;
}

// The template of an entity in the world this thread steps.
KilnResult entity_template(uint32_t entity, uint8_t templ[16]) {
    const uint32_t kind = kmr::mods_world(g_api);
    if (kind == KILN_WORLD_KINDS) return KILN_ERR_WRONG_THREAD;
    const uint64_t session = g_world->game_world_session(kind);
    if (!session) return KILN_ERR_NOT_FOUND;
    KilnObjectRef ref{};
    ref.size = sizeof ref;
    if (g_world->entity_open(g_owner, g_owner, kind, session, entity, &ref) != KILN_OK ||
        g_world->ecs_template_uuid(g_owner, &ref, templ) != KILN_OK)
        return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}

bool world_reads() {
    g_world = g_api ? static_cast<const KilnWorldApi*>(g_api->service(ks(KILN_WORLD_SERVICE), KILN_WORLD_VERSION)) : nullptr;
    return g_world && g_world->header.size >= offsetof(KilnWorldApi, ecs_template_uuid) + sizeof g_world->ecs_template_uuid &&
           g_world->capabilities && g_world->game_world_session && g_world->entity_open && g_world->ecs_template_uuid;
}

bool offsets() {
    const auto cst = [](const char* name, uint32_t* out) {
        int64_t v = -1;
        if (!g_api->constant || g_api->constant(ks(name), &v) != KILN_OK || v < 0) return false;
        *out = static_cast<uint32_t>(v);
        return true;
    };
    const bool draw = cst("visuals/drm.component", &g_off.component) && cst("visuals/drm.scene", &g_off.scene_frame) &&
                      cst("visuals/inst.model", &g_off.instance_model) && cst("visuals/model.guid", &g_off.model_guid) &&
                      cst("visuals/model.ready", &g_off.model_ready) && cst("outline/scene.renderer", &g_off.renderer) &&
                      cst("visuals/scene.models", &g_off.models);
    g_can_wait = g_api->feature && g_api->feature(ks("qualified/visuals.creature_model_loading")) &&
                 cst("visuals/model.mesh", &g_off.model_mesh) && cst("visuals/models.meshes", &g_off.meshes) &&
                 cst("visuals/meshes.stride", &g_off.stride) && cst("visuals/meshes.entries", &g_off.entries) &&
                 cst("visuals/meshes.generation", &g_off.generation) && cst("visuals/meshes.loads", &g_off.loads) &&
                 cst("visuals/meshes.waiting", &g_off.waiting) && cst("visuals/meshes.error", &g_off.error);
    return draw;
}

}  // namespace

void creatures_init(const KilnApi* api, KilnOwner owner, CurrentEntity current) {
    g_api = api;
    g_owner = owner;
    g_current = current;
}

void creatures_ready(const KilnCapsApi* caps) {
    g_caps = caps;
    g_server = g_api->size >= offsetof(KilnApi, side) + sizeof g_api->side && g_api->side && g_api->side() == KILN_SIDE_SERVER;
    if (g_server) {
        if (!world_reads()) {
            report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "need kiln.world's entity reads");
            return;
        }
        g_ready.store(true, std::memory_order_release);
        report(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "a dedicated server says what to draw; players' games draw it");
        return;
    }
    if (kiln_caps_held(caps, ks(kCap))) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "held by the client gate");
        return;
    }
    if (!g_api->feature || !g_api->feature(ks("qualified/visuals.creature_model")) || !Tap::is_resolved() ||
        !gf::world::currentEntityId::is_resolved() || !gf::render::outlineInstance::is_resolved() || !offsets() ||
        !g_api->symbol || g_api->symbol(ks("visuals/ModelChanged"), &g_model_changed) != KILN_OK || !g_model_changed) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
               "this game build's creature drawing program isn't verified for a model change");
        return;
    }
    if (!world_reads()) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "need world.ecs_read (exact client ECS profile)");
        return;
    }
    if (!gf::visuals::acquireModel::is_resolved() || !gf::visuals::releaseModel::is_resolved()) g_can_wait = false;
    std::lock_guard lock(g_state_mu);
    g_faulted.store(false);
    g_set_up = true;
}

// Whether kiln.world reads entities is not known yet in on_ready: it turns world.ecs_read on in its own, which runs
// later (services are made ready in file-name order). Any thread; the row is reported outside the lock.
void creatures_update() {
    for (;;) {
        uint32_t state = KILN_CAP_AVAILABLE, reason = KILN_CAP_REASON_NONE;
        const char* text = nullptr;
        bool lost = false;
        uint64_t mine = 0;
        {
            std::lock_guard lock(g_state_mu);
            if (!g_set_up) return;
            if (g_faulted.load(std::memory_order_acquire)) {
                state = KILN_CAP_UNAVAILABLE;
                reason = KILN_CAP_REASON_FAULTED;
                text = "the creature model hook could not run";
            } else if (!(g_world->capabilities() & KILN_WORLD_CAP_ECS_READ)) {
                state = KILN_CAP_UNAVAILABLE;
                reason = KILN_CAP_REASON_SERVICE_MISSING;
                text = "need world.ecs_read (exact client ECS profile)";
            } else {
                text = g_can_wait ? "a creature's model changes once the new one is loaded"
                                  : "the loading fields aren't known on this build: a new model is swapped in at once, so "
                                    "the creature can be missing for a moment";
            }
            const bool available = state == KILN_CAP_AVAILABLE;
            lost = g_ready.exchange(available, std::memory_order_acq_rel) && !available;
            // As with a lost hook: every row goes, so no change is left half done. A body that already wears a chosen
            // model keeps it until the game makes that body again.
            if (lost) g_table.clear();
            mine = ++g_decision;
        }
        if (lost) (void)sync_hook();  // the hook stays only while it has model references to give back
        report(state, reason, text);
        std::lock_guard lock(g_state_mu);
        if (mine == g_decision) return;  // nothing was decided meanwhile: the row is the newest
    }
}

void creatures_retire(KilnOwner owner) {
    g_table.retire(owner);
    (void)follow_table();
}

void creatures_unload() {
    {
        std::lock_guard lock(g_state_mu);
        g_set_up = false;
        g_ready.store(false, std::memory_order_release);
    }
    {
        std::lock_guard lock(g_hook_mu);
        g_hook.reset();
    }
    g_table.clear();
}

KilnResult KILN_CALL creature_models(KilnOwner owner, const KilnVisualsCreatureModel* rows, uint32_t count,
                                     uint32_t row_size, uint32_t flags) {
    static_assert(KILN_VISUALS_CREATURE_MODELS_REPLACE == int(kReplace) && KILN_VISUALS_CREATURE_MODELS_DROP == int(kDrop));
    static_assert(KILN_VISUALS_MODEL_REFUSED == int(kRefused) && KILN_VISUALS_MODEL_CHOSEN == int(kChosen) &&
                  KILN_VISUALS_MODEL_REASON_NO_OWN_MODEL == int(kNoOwnModel));
    if (!owner || (count && (!rows || row_size < sizeof *rows)) || (flags & ~(kReplace | kDrop)) || count > kMaxCreatures)
        return KILN_ERR_INVALID_ARGUMENT;
    if (!g_ready.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    if (g_server) return KILN_OK;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    std::vector<Row> in;
    in.reserve(count);
    std::map<std::pair<Guid, Guid>, std::pair<Guid, uint32_t>> known;  // a herd in one look is checked once
    for (uint32_t i = 0; i < count; ++i) {
        KilnVisualsCreatureModel r{};
        std::memcpy(&r, reinterpret_cast<const uint8_t*>(rows) + static_cast<size_t>(i) * row_size, sizeof r);
        Row row{r.entity_id, Guid::of(r.template_guid), Guid::of(r.model_guid), {}, kNone};
        if (!row.model.zero()) {
            if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
            const auto [at, fresh] = known.try_emplace({row.templ, row.model});
            if (fresh) {
                uint8_t own[16]{};
                const KilnResult rc = kmr::template_own_model(r.template_guid, own);
                if (rc == KILN_ERR_NOT_FOUND) at->second.second = kNoOwnModel;
                else if (rc != KILN_OK) return rc == KILN_ERR_WRONG_THREAD ? rc : KILN_ERR_UNAVAILABLE;
                else {
                    at->second.first = Guid::of(own);
                    if (!(at->second.first == row.model)) at->second.second = refusal(own, r.model_guid);
                }
            }
            row.own = at->second.first;
            row.refusal = at->second.second;
        }
        in.push_back(row);
    }
    if (const KilnResult rc = g_table.set(owner, in.data(), count, flags); rc != KILN_OK) return rc;
    // world.ecs_read or the hook can go on another thread meanwhile, its clear done before these rows were stored
    if (!g_ready.load(std::memory_order_acquire)) {
        g_table.clear();
        (void)sync_hook();
        return KILN_ERR_UNAVAILABLE;
    }
    return follow_table() ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

KilnResult KILN_CALL creature_model_state(uint32_t entity_id, KilnVisualsCreatureModelState* out) {
    if (!entity_id || !out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_ready.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!follow_table()) return KILN_ERR_UNAVAILABLE;  // the last revert is done: the hook goes; or it is tried again
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    uint8_t templ[16]{};
    const KilnResult here = entity_template(entity_id, templ);
    Seen s;
    // a row of a creature whose id another one has now says nothing about this one
    if (g_table.query(entity_id, &s) && (here != KILN_OK || Guid::of(templ) == s.templ)) {
        out->state = s.state;
        out->reason = s.reason;
        out->revision = s.revision;
        s.own.put(out->own_model);
        (s.revision ? s.drawn : s.own).put(out->drawn_model);
        return KILN_OK;
    }
    if (here != KILN_OK) return here;
    if (const KilnResult rc = kmr::template_own_model(templ, out->own_model); rc != KILN_OK)
        return rc == KILN_ERR_NOT_FOUND || rc == KILN_ERR_WRONG_THREAD ? rc : KILN_ERR_UNAVAILABLE;
    out->state = KILN_VISUALS_MODEL_OWN;
    std::memcpy(out->drawn_model, out->own_model, 16);
    return KILN_OK;
}

KilnResult KILN_CALL model_guid(uint32_t item_id, KilnStr template_name, uint8_t out_guid[16]) {
    if (!out_guid) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out_guid, 0, 16);
    KilnModelRef ref{};
    ref.size = sizeof ref;
    if (item_id) {
        if (template_name.len) return KILN_ERR_INVALID_ARGUMENT;
        ref.kind = KILN_MODEL_REF_ITEM;
        ref.item_id = item_id;
    } else {
        if (!template_name.ptr || !template_name.len || template_name.len >= sizeof ref.key ||
            std::memchr(template_name.ptr, 0, template_name.len))
            return KILN_ERR_INVALID_ARGUMENT;
        ref.kind = KILN_MODEL_REF_PROP;
        std::memcpy(ref.key, template_name.ptr, template_name.len);
    }
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    KilnModelDescriptor d{};
    d.size = sizeof d;
    if (const KilnResult rc = kmr::resolve(&ref, &d); rc != KILN_OK) return rc;
    if (!(d.flags & KILN_MODEL_HAS_MODEL)) return d.reason ? KILN_ERR_UNAVAILABLE : KILN_ERR_NOT_FOUND;
    std::memcpy(out_guid, d.model_guid, 16);
    return KILN_OK;
}

}  // namespace kcm
