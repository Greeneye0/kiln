// SPDX-License-Identifier: MIT
// gate: binder visuals (kiln.visuals creature models: one tap on dynamic_render_model, two program stages, and the engine's own model take, give-back and instance create and remove)
// gate: raw-function visuals/ModelChanged (a jump target inside the program, not a function; every game call goes through kiln.gate.functions)
// Which model a living creature is drawn with (KilnVisualsApi.creature_models). The rows and the change itself are in
// creature_model_core.h; here is the game: the tap, the stages for creatures drawn once, the fields they read, the
// checks on a row and the words for why a change doesn't show (kiln.internal.creature_model). The dedicated server has
// no model on its creatures and draws nothing, so there the rows are only accepted.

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
#include "services/kiln_creature_model.h"
#include "services/kiln_world.h"
#include "../owner_retire.h"

namespace gf = kiln::gate::functions;

namespace kcm {
namespace {

using Tap = gf::visuals::dynamicRenderModel::tap_creatureModel;
constexpr const char* kCap = "visuals.creature_model";
constexpr const char* kPieceCap = "visuals.prop_model";
constexpr uintptr_t kMinUser = 0x10000;  // kiln-game-value: not a game value: Win64 null-guard page floor
// kiln-game-value: not a game value: the engine's render transform (3 x i64 position, 4 x float rotation, 3 x float
// scale, padding), copied whole from the old body to the new one; create reads exactly this much (creature_model_sigdb_test)
constexpr size_t kTransformBytes = 56;
// kiln-game-value: not a game value: renderer MarkDirty flag bit 2 (re-pack and upload the instance), the one the
// engine's own setter of the flag byte passes (visuals/SetUnanimated)
constexpr uint8_t kDirtyUpload = 2;
// kiln-game-value: not a game value: how long a stage works on one slice. kiln.world gives a stage 1 ms and takes one out
// for good that needs more ten times in a row; what is left waits for the next step.
constexpr auto kSliceTime = std::chrono::microseconds(400);
// kiln-game-value: not a game value: the same for the placed pieces' share, which can come after a slice's creatures
constexpr auto kPieceTime = std::chrono::microseconds(300);
// The engine's component ids: FNV-1a 32 of the qualified name. The last three are what a posed body hangs on.
constexpr uint32_t kModelComponent = 0xb8407f03;  // keen::ecs::ModelComponent
constexpr uint32_t kPosed[] = {0xb4c3563e,        // keen::ecs::AnimationGraphComponent2
                               0xb885b53b,        // keen::ecs::ItemCollectionComponent
                               0x9d32f376};       // keen::ecs::DynamicItemCollectionComponent
constexpr uint32_t kToldAtMost = 8;  // kiln-game-value: not a game value: failed swaps told in the log

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
CurrentEntity g_current = nullptr;
const KilnCapsApi* g_caps = nullptr;
const KilnWorldApi* g_world = nullptr;

// Offsets from sigdb (features visuals.creature_model and visuals.creature_model_loading).
struct Offsets {
    uint32_t component, scene_frame, instance_model, model_guid, model_ready, renderer, models;
    uint32_t model_mesh, meshes, stride, entries, generation, loads, waiting, error;
    uint32_t instance_transform, instance_unanimated;  // visuals.creature_model_static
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

// Never destroyed: the program's threads may outlive the plugin's statics.
Table& g_table = *new Table();
Table& g_pieces = *new Table(kPieces);  // placed pieces (KILN_VISUALS_CREATURE_MODELS_FIXED)
bool wanted() { return g_table.wanted() || g_pieces.wanted(); }
void clear_tables() {
    g_table.clear();
    g_pieces.clear();
}

std::mutex g_hook_mu;
gf::Subscription g_hook;
std::atomic<bool> g_tapped_in{false};  // the tap is linked: only then may a stage tell its creatures from the others
std::chrono::steady_clock::time_point g_hook_again{};  // not tried before this; g_hook_mu
uint32_t g_hook_refused = 0;
bool g_hook_posted = false;  // hook_again waits for the client world's next step; g_hook_mu

// A creature with none of dynamic_render_model's five components is drawn once, by static_render_model, and the tap
// never meets it. Two stages on programs that run over it every step come to the tap's decisions and make the swap with
// the game's own create and remove: after move_model (every creature that moves, before it is posed) and before
// pose_model_2 (the animated ones that never move). Both programs write RenderScene and read ModelComponent on the
// client world's thread, after dynamic_render_model.
struct Stage {
    const char* program;
    int32_t when;
    std::atomic<int32_t> component{-1}, scene{-1};  // ModelComponent and RenderScene in the program's lists
    KilnHandle wrap = 0;                             // g_hook_mu
    // For the line: slices without a RenderScene, creatures without a ModelComponent, slices kiln.world didn't go through
    // and its last code, slices that ran out of time.
    std::atomic<uint32_t> no_scene{0}, no_component{0}, not_through{0}, late{0};
    std::atomic<int32_t> code{0};
};
Stage g_stages[2] = {{"move_model", KILN_WRAP_AFTER}, {"pose_model_2", KILN_WRAP_BEFORE}};
// A placed piece neither moves nor is posed: static_render_model, an INIT program, runs over it once, in the step it is
// new, and nothing does after it. This stage meets it there; one that stands already is looked up by its id from the
// two stages above (look_at_pieces). Its loss leaves the creatures' stages alone.
Stage g_first{"static_render_model", KILN_WRAP_AFTER};
std::atomic<bool> g_pieces_supported{false};  // creatures_ready; off for good if this stage is refused
const char* g_pieces_why = "";                // g_hook_mu
std::atomic<bool> g_pieces_lost{false};       // just gone off: the rows and the capability row still have to follow
std::atomic<bool> g_stages_supported{false};  // creatures_ready; off for good if the wraps are refused later
// Why a creature drawn once can't be changed, or why the stages aren't in yet; g_hook_mu.
const char* g_stages_why = "";
std::atomic<bool> g_off_thread{false};  // a stage got a slice off the world's thread, where it may do nothing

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

void report(const char* cap, uint32_t state, uint32_t reason, const char* text) {
    if (g_caps && g_caps->report) g_caps->report(g_owner, ks(cap), state, reason, ks(text));
}
void report(uint32_t state, uint32_t reason, const char* text) { report(kCap, state, reason, text); }
void report_both(uint32_t state, uint32_t reason, const char* text) {
    report(kCap, state, reason, text);
    report(kPieceCap, state, reason, text);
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

// A body with a pose gets its joints only on the pose's skeleton, which is the own model's, and with joints of its own.
// Without them the game never draws it, and says nothing (docs/re/models.md section 5).
bool drawable(const kmr::Skeleton& own, const kmr::Skeleton& model) {
    return !std::memcmp(own.guid, model.guid, sizeof own.guid) && !(own.joints > 0 && model.joints == 0);
}

// The game, as the tap and the stages see it. Every method is called from inside a client render program. `direct` (a
// stage): handle() and renderer() get the ModelComponent and the RenderScene themselves, and a changed model is only
// noted in `target` for the stage to swap in.
struct Game {
    bool direct = false;
    Guid target{};
    bool current(void* context, uint32_t* id) { return g_current(context, id, nullptr); }
    Match match(uint32_t entity, const Guid& templ) {
        KilnObjectRef ref{};
        KilnResult why = KILN_OK;
        uint8_t guid[16];
        if (!client_entity(entity, &ref, &why) || g_world->ecs_template_uuid(g_owner, &ref, guid) != KILN_OK) return kAbsent;
        return Guid::of(guid) == templ ? kMatches : kOtherTemplate;
    }
    // Nothing has the id any more, or another creature does.
    bool gone(uint32_t entity, const Guid& templ) {
        KilnObjectRef ref{};
        KilnResult why = KILN_OK;
        if (!client_entity(entity, &ref, &why)) return why == KILN_ERR_NOT_FOUND;
        uint8_t guid[16];
        return g_world->ecs_template_uuid(g_owner, &ref, guid) == KILN_OK && !(Guid::of(guid) == templ);
    }
    // The creature's ModelComponent ([rsp + drm.component] in the tap): the render instance's handle is its first field.
    bool handle(void* at, uint32_t* out) {
        const uintptr_t component = direct ? reinterpret_cast<uintptr_t>(at)
                                           : pointer(reinterpret_cast<uintptr_t>(at) + g_off.component);
        return component && read(component, out);
    }
    // The program's RenderScene ([rbp - n] in the tap); the model manager hangs off the scene renderer and lives with
    // the game.
    uintptr_t renderer(void* at) {
        const uintptr_t scene =
            direct ? reinterpret_cast<uintptr_t>(at)
                   : pointer(reinterpret_cast<uintptr_t>(at) + static_cast<int8_t>(g_off.scene_frame));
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
    Fit fits(const Guid& own, const Guid& model) {
        uint8_t mine[16], theirs[16];
        own.put(mine);
        model.put(theirs);
        kmr::Skeleton a{}, b{};
        if (kmr::skeleton(mine, &a) != KILN_OK || kmr::skeleton(theirs, &b) != KILN_OK) return kUnreadable;
        return drawable(a, b) ? kFits : kOtherSkeleton;
    }
    // A piece's model is drawn as it stands, whatever its skeleton, unless the game poses the piece: then the creature's
    // rule holds. Asked right before a swap, of the entity itself.
    Fit fits_piece(uint32_t entity, const Guid& own, const Guid& model);
    // The tap jumps into the program's own "model changed" branch; a stage gets anything but null.
    void* model_changed(const Guid& model) {
        target = model;
        return direct ? static_cast<void*>(&target) : reinterpret_cast<void*>(g_model_changed);
    }
};
Game g_game;

// One entity's component in the client world, from inside its programs; null: it has none. No object with a destructor
// here. A structure change moves it, so the pointer is good for this one look.
struct ComponentSlice {
    void* data;
    uint64_t size;
};
bool guarded_component(uintptr_t world, uint32_t type, uint32_t entity, ComponentSlice* out) {
    __try {
        return gf::world::getComponent::call(g_owner, out, reinterpret_cast<void*>(world), type, entity).ok();
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
uintptr_t client_world() {
    return g_api->size >= offsetof(KilnApi, world) + sizeof g_api->world && g_api->world ? g_api->world(KILN_WORLD_CLIENT) : 0;
}
void* model_component(uint32_t entity) {
    const uintptr_t world = client_world();
    ComponentSlice s{nullptr, 0};
    // its size is part of the check: Kiln writes the handle, its first and only field
    return world && guarded_component(world, kModelComponent, entity, &s) && s.size == sizeof(uint32_t) ? s.data : nullptr;
}
Fit Game::fits_piece(uint32_t entity, const Guid& own, const Guid& model) {
    const uintptr_t world = client_world();
    if (!world) return kUnreadable;
    for (const uint32_t type : kPosed) {
        ComponentSlice s{nullptr, 0};
        if (!guarded_component(world, type, entity, &s)) return kUnreadable;
        if (s.data) return fits(own, model);
    }
    return kFits;
}

// What Table::visit and tend read and write, in the tap event's shape.
struct StageEvent {
    void* context;
    void* stackPtr;   // the creature's ModelComponent
    void* frameBase;  // the RenderScene
    void* nextIp;     // set: swap the body
    uint64_t modelLo, modelHi;
};

// The game's own create and remove: the new body first, and the old one goes only when there is a new one. With anything
// but kSwapped the old body stays, and the next pass finds it.
Count swap_body(Game& game, void* scene, uint32_t* component, const Guid& model, uint32_t piece) {
    const uintptr_t r = game.renderer(scene);
    uint32_t old = 0;
    if (!r || !read(reinterpret_cast<uintptr_t>(component), &old) || !old) return kNotRead;
    void* const renderer = reinterpret_cast<void*>(r);
    const auto found = gf::render::outlineInstance::call(g_owner, renderer, old, true);
    if (!found.ok() || !found.value) return kNoInstance;
    const auto was = reinterpret_cast<uintptr_t>(found.value);
    uint8_t transform[kTransformBytes], guid[16], unanimated = 0;
    if (!kvis::seh::copy_in(was + g_off.instance_transform, transform, sizeof transform) ||
        !read(was + g_off.instance_unanimated, &unanimated))
        return kNotRead;
    model.put(guid);
    const auto made = gf::render::createInstance::call(g_owner, renderer, guid, transform);
    if (!made.ok() || !made.value) return kNotMade;
    const uint32_t fresh = made.value;
    if (unanimated) {  // what the render programs set once on a body without an animation graph input
        const auto body = gf::render::outlineInstance::call(g_owner, renderer, fresh, true);
        if (body.ok() && body.value &&
            kvis::seh::copy_out(reinterpret_cast<uintptr_t>(body.value) + g_off.instance_unanimated, &unanimated, 1))
            (void)gf::render::outlineMarkDirty::call(g_owner, renderer, body.value, kDirtyUpload);
    }
    struct {
        const uint32_t* data;
        uint64_t count;
    } goes{&old, 1};
    // Do not publish into a component that went away or changed while the renderer made the replacement. Only a
    // placed piece needs GetComponent: the creature path also runs on builds without that lookup.
    uint32_t current = 0;
    const bool worn = (!piece || (model_component(piece) == component &&
                                  read(reinterpret_cast<uintptr_t>(component), &current) && current == old)) &&
                      kvis::seh::copy_out(reinterpret_cast<uintptr_t>(component), &fresh, sizeof fresh);
    if (!worn) goes.data = &fresh;
    if (!gf::render::removeInstances::call(g_owner, renderer, &goes).ok())
        logf(KILN_LOG_WARN, "creature model: the game did not remove a body");
    return worn ? kSwapped : kNotRead;
}

// What a count says in the line; also why a swap failed.
constexpr std::pair<Count, const char*> kWords[] = {
    {kNotHere, "not in the client world"},
    {kTemplate, "another template under the id"},
    {kNoBody, "no body yet"},
    {kNoRenderer, "no scene or model manager"},
    {kNoInstance, "the renderer doesn't know the body"},
    {kWaiting, "still loading"},
    {kBones, "another skeleton or no joints, so it would not be drawn"},
    {kBonesUnread, "a skeleton couldn't be read, so it might not be drawn"},
    {kSwapped, "Kiln's stage changed its body"},
    {kNotMade, "the game made no new body"},
    {kNotRead, "the old body couldn't be read or replaced"},
    {kNotTaken, "the game did not take the swap"},
    {kForeign, "drawn with a model the game chose itself"}};
const char* words_of(Count what) {
    for (const auto& [which, words] : kWords)
        if (which == what) return words;
    return "";
}

struct Pass {
    KilnGameSlice* slice;
    Stage* stage;
    uint32_t left;  // creatures with a row still to come: none, and the rest of the slice isn't gone through
    Clock::time_point began = Clock::now();
    Game game{true};
    void* scene = nullptr;
};

void told_failure(uint32_t entity, Count what) {
    static std::atomic<uint32_t> told{0};
    if (what != kSwapped && told.fetch_add(1, std::memory_order_relaxed) < kToldAtMost)
        logf(KILN_LOG_WARN, "creature model: %u keeps its body for now: %s", entity, words_of(what));
}
void swap_if_asked(Table& table, StageEvent& event, Game& game, uint32_t entity) {
    if (!event.nextIp) return;
    const Count what = swap_body(game, event.frameBase, static_cast<uint32_t*>(event.stackPtr), game.target,
                                 &table == &g_pieces ? entity : 0);
    table.note(entity, what);
    told_failure(entity, what);
}

void on_draw(Tap::ModifyEvent& event) {
    // nextIp starts at the current instruction. A creature may redirect the game to its model-changed branch.
    void* const resume = event.nextIp;
    g_table.apply(event, g_game);
    if (event.nextIp != resume || !g_pieces.wanted()) return;

    // A highlighted piece may have no other stage. Keep the game's registers intact: its own branch removes
    // the old body *before* trying to create a new one, and creation can fail. Use the stage's swap here too.
    Game game;
    StageEvent piece{event.context, event.stackPtr, event.frameBase, nullptr, event.modelLo, event.modelHi};
    g_pieces.apply(piece, game);
    uint32_t entity = 0;
    if (!piece.nextIp || !game.current(piece.context, &entity)) return;
    piece.stackPtr = reinterpret_cast<void*>(pointer(reinterpret_cast<uintptr_t>(piece.stackPtr) + g_off.component));
    swap_if_asked(g_pieces, piece, game, entity);
}
void* scene_of(Pass& p, uint64_t* iter) {
    uint32_t size = 0;
    uint8_t writable = 0;
    void* scene = g_world->game_slice_slot(p.slice, iter, KILN_GAME_LIST_SYS_WRITE,
                                           p.stage->scene.load(std::memory_order_relaxed), &size, &writable);
    if (!scene) p.stage->no_scene.fetch_add(1, std::memory_order_relaxed);
    return scene;
}

uint32_t KILN_CALL stage_entity(uint64_t* iter, uint32_t, KilnEntity entity, void* user) {
    Pass& p = *static_cast<Pass*>(user);
    uint32_t size = 0;
    uint8_t writable = 0;
    if (!p.scene) {
        p.scene = scene_of(p, iter);
        if (!p.scene) return 1;
        StageEvent before{nullptr, nullptr, p.scene, nullptr, 0, 0};
        g_table.tend(before, p.game);
    }
    if (!g_table.has(entity)) return p.left == 0;
    const Clock::time_point now = Clock::now();
    if (now - p.began > kSliceTime) {
        p.stage->late.fetch_add(1, std::memory_order_relaxed);
        return 1;
    }
    if (p.left) --p.left;
    void* component = g_world->game_slice_slot(p.slice, iter, KILN_GAME_LIST_READ,
                                               p.stage->component.load(std::memory_order_relaxed), &size, &writable);
    if (!component || size < sizeof(uint32_t)) {
        p.stage->no_component.fetch_add(1, std::memory_order_relaxed);
        return p.left == 0;
    }
    StageEvent event{nullptr, component, p.scene, nullptr, 0, 0};
    g_table.visit(event, p.game, entity, p.slice->step, now);
    swap_if_asked(g_table, event, p.game, entity);
    return p.left == 0;
}

bool may_work(const KilnGameSlice* slice) {
    if (!g_tapped_in.load(std::memory_order_acquire) || !wanted() || !slice || slice->world_kind != KILN_WORLD_CLIENT ||
        !slice->count || !slice->entity_ids)
        return false;
    if (slice->thread_is_world) return true;
    g_off_thread.store(true, std::memory_order_relaxed);
    return false;
}
void through(Pass& pass, KilnSliceEntityFn each) {
    if (const KilnResult rc = g_world->game_slice_iterate(pass.slice, each, &pass); rc != KILN_OK) {
        pass.stage->code.store(rc, std::memory_order_relaxed);
        pass.stage->not_through.fetch_add(1, std::memory_order_relaxed);
    }
}
uint32_t count_rows(Table& table, const KilnGameSlice* slice) {
    uint32_t mine = 0;
    const auto* ids = reinterpret_cast<const uint8_t*>(slice->entity_ids);
    for (uint32_t i = 0; i < slice->count; ++i)
        mine += table.has(*reinterpret_cast<const uint32_t*>(ids + size_t{i} * slice->entity_stride));
    return mine;
}

// After static_render_model: the new entities of this step, each just drawn with its own model. What the time doesn't
// allow is looked at later (look_at_pieces), as is every one that has to wait for its model.
uint32_t KILN_CALL first_drawn(uint64_t* iter, uint32_t, KilnEntity entity, void* user) {
    Pass& p = *static_cast<Pass*>(user);
    if (!g_pieces.has(entity)) return p.left == 0;
    if (!p.scene && !(p.scene = scene_of(p, iter))) return 1;
    if (p.left) --p.left;
    uint32_t size = 0;
    uint8_t writable = 0;
    void* component = g_world->game_slice_slot(p.slice, iter, KILN_GAME_LIST_WRITE,
                                               p.stage->component.load(std::memory_order_relaxed), &size, &writable);
    if (!component || size != sizeof(uint32_t)) {
        p.stage->no_component.fetch_add(1, std::memory_order_relaxed);
        return p.left == 0;
    }
    const Clock::time_point now = Clock::now();
    const bool late = now - p.began > kPieceTime;
    if (late) p.stage->late.fetch_add(1, std::memory_order_relaxed);
    StageEvent event{nullptr, component, p.scene, nullptr, 0, 0};
    g_pieces.meet(event, p.game, entity, late, now);
    swap_if_asked(g_pieces, event, p.game, entity);
    return p.left == 0;
}
void KILN_CALL on_first(KilnGameSlice* slice, void* user) {
    if (!g_pieces.wanted() || !may_work(slice)) return;
    const uint32_t mine = count_rows(g_pieces, slice);
    if (!mine) return;
    Pass pass{slice, static_cast<Stage*>(user), mine};
    through(pass, &first_drawn);
    g_pieces.flush();
}

// The pieces that stand already and don't look as chosen yet, once in a world step.
uint32_t KILN_CALL look_at_pieces(uint64_t* iter, uint32_t, KilnEntity, void* user) {
    Pass& p = *static_cast<Pass*>(user);
    void* const scene = scene_of(p, iter);
    if (!scene) return 1;
    StageEvent before{nullptr, nullptr, scene, nullptr, 0, 0};
    g_pieces.tend(before, p.game);
    uint32_t entity = 0;
    for (;;) {
        const Clock::time_point now = Clock::now();
        if (now - p.began > kPieceTime || !g_pieces.next(&entity)) break;
        StageEvent event{nullptr, nullptr, scene, nullptr, 0, 0};
        g_pieces.inspect(event, p.game, entity, &model_component, now);
        swap_if_asked(g_pieces, event, p.game, entity);
    }
    return 1;  // one entity of the slice is enough: only its RenderScene was wanted
}

void KILN_CALL on_stage(KilnGameSlice* slice, void* user) {
    if (!may_work(slice)) return;
    // the first of the two stages in a step that gets a slice
    if (g_pieces.wanted() && g_pieces.new_step(slice->step) && (g_pieces.begin_look() || g_pieces.tending())) {
        Pass pass{slice, static_cast<Stage*>(user), 0};
        through(pass, &look_at_pieces);
        g_pieces.flush();
    }
    if (!g_table.wanted()) return;
    // most slices hold no changed creature: the ids are looked at before the program's iterator is set up
    const uint32_t mine = count_rows(g_table, slice);
    if (!mine && !g_table.tending()) return;
    Pass pass{slice, static_cast<Stage*>(user), mine};
    through(pass, &stage_entity);
}

// g_hook_mu held.
void remove_stage(Stage& s) {
    if (s.wrap && g_world) (void)g_world->game_program_unwrap(s.wrap);
    s.wrap = 0;
}
void remove_stages() {
    for (Stage& s : g_stages) remove_stage(s);
    remove_stage(g_first);
}
int32_t slot_of(int32_t program, int32_t list, const char* name) {
    KilnStr names[32]{};
    const int32_t n = g_world->game_program_list(KILN_WORLD_CLIENT, program, list, names, 32);
    for (int32_t i = 0; i < n && i < 32; ++i)
        if (std::string_view(names[i].ptr, names[i].len) == name) return i;
    return -1;
}
// g_hook_mu held. Placed pieces also need the shared stages to look up pieces already standing.
bool pieces_off(const char* why) {
    if (!g_pieces_supported.exchange(false)) return true;
    g_pieces_why = why;
    g_pieces_lost = true;
    logf(KILN_LOG_WARN, "prop model: off: %s", why);
    return true;
}

// g_hook_mu held, the other two stages are in. The stage that meets new pieces: only while a piece has a row.
bool add_first_stage() {
    if (!g_pieces.wanted()) {
        remove_stage(g_first);
        return true;
    }
    if (g_first.wrap || !g_pieces_supported) return true;
    const int32_t program = g_world->game_program_find(KILN_WORLD_CLIENT, ks(g_first.program));
    if (program < 0) return pieces_off("the client world has no program static_render_model");
    const int32_t component = slot_of(program, KILN_GAME_LIST_WRITE, "ModelComponent");
    const int32_t scene = slot_of(program, KILN_GAME_LIST_SYS_WRITE, "RenderScene");
    if (component < 0 || scene < 0) return pieces_off("the game's static_render_model no longer has ModelComponent and RenderScene");
    g_first.component.store(component, std::memory_order_relaxed);
    g_first.scene.store(scene, std::memory_order_relaxed);
    const KilnResult rc = g_world->game_program_wrap(g_owner, KILN_WORLD_CLIENT, program, g_first.when, 0, &on_first, &g_first,
                                                     &g_first.wrap);
    if (rc == KILN_OK) return true;
    g_first.wrap = 0;
    if (rc == KILN_ERR_UNAVAILABLE) return pieces_off("kiln.world can't add to static_render_model here");
    g_pieces_why = "kiln.world did not take Kiln's stage on static_render_model yet";
    return false;
}
// g_hook_mu held. False: not in yet for a reason that may pass (the client world is still starting).
bool add_stages() {
    if (!g_stages_supported) return true;
    for (Stage& s : g_stages) {
        if (s.wrap) continue;
        const int32_t program = g_world->game_program_find(KILN_WORLD_CLIENT, ks(s.program));
        if (program < 0) {
            g_stages_why = "the client world's programs aren't there yet";
            return false;
        }
        const int32_t component = slot_of(program, KILN_GAME_LIST_READ, "ModelComponent");
        const int32_t scene = slot_of(program, KILN_GAME_LIST_SYS_WRITE, "RenderScene");
        if (component < 0 || scene < 0) {
            g_stages_why = "the game's move_model or pose_model_2 no longer has ModelComponent and RenderScene";
            g_stages_supported = false;
            remove_stages();
            return pieces_off(g_stages_why);
        }
        s.component.store(component, std::memory_order_relaxed);
        s.scene.store(scene, std::memory_order_relaxed);
        const KilnResult rc = g_world->game_program_wrap(g_owner, KILN_WORLD_CLIENT, program, s.when, 0, &on_stage, &s, &s.wrap);
        if (rc == KILN_ERR_UNAVAILABLE) {
            g_stages_why = "kiln.world can't add to the client world's programs here (systems.wraps.client is off)";
            g_stages_supported = false;
            remove_stages();
            return pieces_off(g_stages_why);
        }
        if (rc != KILN_OK) {
            g_stages_why = "kiln.world did not take Kiln's stage on the game's program";
            s.wrap = 0;
            return false;
        }
    }
    g_stages_why = "";
    return add_first_stage();
}

void disabled(KilnHandle) {
    {
        std::lock_guard lock(g_state_mu);
        g_faulted.store(true, std::memory_order_release);
        g_ready.store(false, std::memory_order_release);
        ++g_decision;
    }
    clear_tables();
    report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "the creature model hook could not run");
    report(kPieceCap, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "the drawing hook could not run");
}

void KILN_CALL hook_again(void*);

// g_hook_mu held.
void post_again() {
    if (!g_hook_posted && g_api->post_world)
        g_hook_posted = g_api->post_world(g_owner, KILN_WORLD_CLIENT, &hook_again, nullptr) == KILN_OK;
}

// The hook and the stages are set exactly while the table has something to do. Never called from inside them.
// KILN_HOOKS_ERR_UNCHECKED: not now (a thread of the game stood in the bytes to replace, or could not be checked, and
// nothing was written). The rows stay, and the client world's steps try again whether anybody asks or not. The stages
// going in or not says nothing about the hook's creatures.
KilnResult sync_hook() {
    std::lock_guard lock(g_hook_mu);
    if (!wanted() || g_faulted.load(std::memory_order_acquire)) {
        g_tapped_in.store(false, std::memory_order_release);
        remove_stages();
        g_hook.reset();
        return KILN_OK;
    }
    constexpr auto kNotNow = static_cast<KilnResult>(KILN_HOOKS_ERR_UNCHECKED);
    const bool ready = g_ready.load(std::memory_order_acquire);
    if (!g_hook) {
        if (!ready) return kNotNow;  // off or unloading: no new hook
        const auto now = std::chrono::steady_clock::now();
        if (now < g_hook_again) {
            post_again();
            return kNotNow;
        }
        g_hook = Tap::modify<&on_draw>(g_owner, 0, 0, "visuals/CreatureModelDraw", &disabled);
        if (!g_hook) {
            const KilnResult rc = g_hook.status();
            if (rc != kNotNow) return rc == KILN_OK ? static_cast<KilnResult>(KILN_ERR_UNAVAILABLE) : rc;
            // every try stops the game's other threads for its check: a few a second, then seldom
            ++g_hook_refused;
            g_hook_again = now + (g_hook_refused < 20 ? std::chrono::milliseconds(250) : std::chrono::milliseconds(5000));
            if (g_hook_refused == 1 || g_hook_refused == 20)
                logf(KILN_LOG_WARN, "creature model: the drawing hook was refused %u time(s) (a game thread could not be "
                                    "checked); tried again", g_hook_refused);
            post_again();
            return kNotNow;
        }
        g_hook_refused = 0;  // the next install starts over with short waits
        g_tapped_in.store(true, std::memory_order_release);
    }
    if (ready && !add_stages()) post_again();
    return KILN_OK;
}

// The hook after the table changed, or tried again. False: a refusal that is not "not now", at whichever try. That is a
// fault: creature models are off for the session and nothing tries again.
bool follow_table() {
    const KilnResult rc = sync_hook();
    if (g_pieces_lost.exchange(false)) {  // told outside g_hook_mu
        g_pieces.clear();
        report(kPieceCap, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
               "a drawing stage needed to change placed pieces could not be set, so they keep their own model");
        (void)sync_hook();
    }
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

// Why a creature whose own model is `own` could not wear `model`; kNone also when this game can't tell (now): a stage
// asks again before its swap.
uint32_t refusal(const uint8_t own[16], const uint8_t model[16]) {
    kmr::Skeleton mine{}, theirs{};
    const KilnResult want = kmr::skeleton(model, &theirs);
    if (want == KILN_ERR_NOT_FOUND) return kUnknownModel;
    if (want != KILN_OK || kmr::skeleton(own, &mine) != KILN_OK) return kNone;
    return drawable(mine, theirs) ? kNone : kSkeleton;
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
    g_stages_supported = draw && g_api->feature && g_api->feature(ks("qualified/visuals.creature_model_static")) &&
                         cst("visuals/inst.transform", &g_off.instance_transform) &&
                         cst("visuals/inst.unanimated", &g_off.instance_unanimated);
    return draw;
}

// kiln.world has the wrap members, and the game's create and remove are there.
void check_stages() {
    if (g_stages_supported &&
        (!gf::render::createInstance::is_resolved() || !gf::render::removeInstances::is_resolved()))
        g_stages_supported = false;
    if (!g_stages_supported) {
        g_stages_why = "the game's create and remove of a body aren't verified";
    } else if (g_world->header.size < offsetof(KilnWorldApi, game_slice_slot) + sizeof g_world->game_slice_slot ||
               !g_world->game_program_find || !g_world->game_program_list || !g_world->game_program_wrap ||
               !g_world->game_program_unwrap || !g_world->game_slice_iterate || !g_world->game_slice_slot) {
        g_stages_why = "kiln.world can't add to the client world's programs";
        g_stages_supported = false;
    }
    g_pieces_supported = g_stages_supported && gf::world::getComponent::is_resolved() &&
                         g_api->size >= offsetof(KilnApi, world) + sizeof g_api->world && g_api->world;
    if (!g_pieces_supported) g_pieces_why = g_stages_why[0] ? g_stages_why : "the game's component lookup isn't verified";
}

// The words for one creature's counts (kiln.internal.creature_model).
KilnResult KILN_CALL why(uint32_t entity, char* out, uint32_t cap) {
    if (!entity || !out || !cap) return KILN_ERR_INVALID_ARGUMENT;
    Counts c{};
    const bool piece = !g_table.counts(entity, &c);
    if (piece && !g_pieces.counts(entity, &c)) return KILN_ERR_NOT_FOUND;
    std::string line;
    if (piece) {
        line = "a placed piece: looked at " + std::to_string(c[kStageVisit]) + " times, met by the drawing program " +
               std::to_string(c[kTapVisit]);
        for (const auto& [which, words] : kWords)
            if (c[which]) line += std::string(", ") + words + " " + std::to_string(c[which]);
    } else if (!c[kTapVisit] && !c[kStageVisit]) {
        line = "neither the drawing program nor Kiln's stage for creatures drawn once has met it since the choice "
               "(what neither moves nor is animated is drawn once and not met again: a placed prop has PropModels for it)";
    } else {
        line = "met by the drawing program " + std::to_string(c[kTapVisit]) + " times, by Kiln's stage for creatures "
               "drawn once " + std::to_string(c[kStageVisit]);
        for (const auto& [which, words] : kWords)
            if (c[which]) line += std::string(", ") + words + " " + std::to_string(c[which]);
    }
    {
        std::lock_guard lock(g_hook_mu);
        if (!g_hook)
            line += "; the drawing hook isn't in (refused " + std::to_string(g_hook_refused) +
                    " times: a game thread stood in it or couldn't be checked), and without it nothing is changed";
        if (piece && g_pieces_why[0]) line += std::string("; a piece's new model waits: ") + g_pieces_why;
        if (!g_stages_supported) {
            line += std::string("; a creature that is drawn once can't be changed on this game build: ") + g_stages_why;
        } else if (g_stages_why[0]) {
            line += std::string("; creatures drawn once wait: ") + g_stages_why;
        } else {
            for (const Stage& s : g_stages) {
                line += std::string("; Kiln's stage on ") + s.program;
                KilnGameWrapInfo w{};
                w.size = sizeof w;
                if (!s.wrap || !g_world->game_wrap_info || g_world->game_wrap_info(s.wrap, &w) != KILN_OK) {
                    line += " isn't in";
                    continue;
                }
                if (w.state == KILN_WRAP_REFUSED || w.state == KILN_WRAP_REMOVED || w.disabled != KILN_WRAP_OK)
                    line += " is off";
                else if (w.state == KILN_WRAP_PENDING)
                    line += " isn't in yet";
                else if (!w.calls)
                    line += " hasn't run";
                else
                    line += " ran " + std::to_string(w.calls) + " times";
                if (w.detail[0]) line += std::string(" (") + w.detail + ")";
                const auto add = [&](const char* words, const std::atomic<uint32_t>& n) {
                    if (const uint32_t v = n.load(std::memory_order_relaxed)) line += std::string(", ") + words + " " + std::to_string(v);
                };
                add("without the RenderScene", s.no_scene);
                add("without the ModelComponent", s.no_component);
                add("couldn't go through its creatures", s.not_through);
                if (const int32_t code = s.code.load(std::memory_order_relaxed)) line += " (code " + std::to_string(code) + ")";
                add("out of time", s.late);
            }
        }
    }
    if (g_off_thread.load(std::memory_order_relaxed))
        line += "; the game ran a part of Kiln's stage off the world's thread, where it does nothing";
    const size_t n = std::min<size_t>(line.size(), cap - 1);
    std::memcpy(out, line.data(), n);
    out[n] = '\0';
    return KILN_OK;
}
const KilnCreatureModelApi kWhy{{sizeof(KilnCreatureModelApi), KILN_CREATURE_MODEL_VERSION}, &why};

}  // namespace

void creatures_init(const KilnApi* api, KilnOwner owner, CurrentEntity current) {
    g_api = api;
    g_owner = owner;
    g_current = current;
}

KilnResult creatures_register(const KilnApi* api, KilnOwner owner) {
    return api->register_service(owner, KilnStr{KILN_CREATURE_MODEL_SERVICE, sizeof(KILN_CREATURE_MODEL_SERVICE) - 1}, &kWhy);
}

void creatures_ready(const KilnCapsApi* caps) {
    g_caps = caps;
    g_server = g_api->size >= offsetof(KilnApi, side) + sizeof g_api->side && g_api->side && g_api->side() == KILN_SIDE_SERVER;
    if (g_server) {
        if (!world_reads()) {
            report_both(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "need kiln.world's entity reads");
            return;
        }
        g_ready.store(true, std::memory_order_release);
        report(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "a dedicated server says what to draw; players' games draw it");
        report(kPieceCap, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "a dedicated server says what to draw; players' games draw it");
        return;
    }
    if (kiln_caps_held(caps, ks(kCap))) {
        report_both(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "held by the client gate");
        return;
    }
    if (!g_api->feature || !g_api->feature(ks("qualified/visuals.creature_model")) || !Tap::is_resolved() ||
        !gf::world::currentEntityId::is_resolved() || !gf::render::outlineInstance::is_resolved() || !offsets() ||
        !g_api->symbol || g_api->symbol(ks("visuals/ModelChanged"), &g_model_changed) != KILN_OK || !g_model_changed) {
        report_both(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
               "this game build's creature drawing program isn't verified for a model change");
        return;
    }
    if (!world_reads()) {
        report_both(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "need world.ecs_read (exact client ECS profile)");
        return;
    }
    if (!gf::visuals::acquireModel::is_resolved() || !gf::visuals::releaseModel::is_resolved()) g_can_wait = false;
    check_stages();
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
            } else if (!g_stages_supported) {
                text = "only a creature the drawing program draws every step can change its model here: one that is drawn "
                       "once keeps its own";
            } else {
                text = g_can_wait ? "a creature's model changes once the new one is loaded"
                                  : "the loading fields aren't known on this build: a new model is swapped in at once, so "
                                    "the creature can be missing for a moment";
            }
            const bool available = state == KILN_CAP_AVAILABLE;
            lost = g_ready.exchange(available, std::memory_order_acq_rel) && !available;
            // As with a lost hook: every row goes, so no change is left half done. A body that already wears a chosen
            // model keeps it until the game makes that body again.
            if (lost) clear_tables();
            mine = ++g_decision;
        }
        if (lost) (void)sync_hook();  // the hook stays only while it has model references to give back
        report(state, reason, text);
        if (state != KILN_CAP_AVAILABLE) report(kPieceCap, state, reason, text);
        else if (kiln_caps_held(g_caps, ks(kPieceCap)))
            report(kPieceCap, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "held by the client gate");
        else if (!g_pieces_supported)
            report(kPieceCap, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
                   "this game build can't change the model of a prop that stands: a placed piece keeps its own");
        else report(kPieceCap, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE,
                    g_can_wait ? "a placed piece's model changes once the new one is loaded"
                               : "the loading fields aren't known on this build: a new model is swapped in at once, so a "
                                 "piece can be missing for a moment");
        std::lock_guard lock(g_state_mu);
        if (mine == g_decision) return;  // nothing was decided meanwhile: the row is the newest
    }
}

void creatures_retire(KilnOwner owner) {
    g_table.retire(owner);
    g_pieces.retire(owner);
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
        g_tapped_in.store(false, std::memory_order_release);
        remove_stages();
        g_hook.reset();
    }
    clear_tables();
}

KilnResult KILN_CALL creature_models(KilnOwner owner, const KilnVisualsCreatureModel* rows, uint32_t count,
                                     uint32_t row_size, uint32_t flags) {
    static_assert(KILN_VISUALS_CREATURE_MODELS_REPLACE == int(kReplace) && KILN_VISUALS_CREATURE_MODELS_DROP == int(kDrop));
    static_assert(KILN_VISUALS_MODEL_REFUSED == int(kRefused) && KILN_VISUALS_MODEL_CHOSEN == int(kChosen) &&
                  KILN_VISUALS_MODEL_REASON_NO_OWN_MODEL == int(kNoOwnModel));
    constexpr uint32_t kFixed = KILN_VISUALS_CREATURE_MODELS_FIXED;
    const bool pieces = flags & kFixed;
    if (!owner || (count && (!rows || row_size < sizeof *rows)) || (flags & ~(kReplace | kDrop | kFixed)) ||
        count > (pieces ? kMaxPieces : kMaxCreatures))
        return KILN_ERR_INVALID_ARGUMENT;
    if (!g_ready.load(std::memory_order_acquire) || (pieces && !g_server && !g_pieces_supported)) return KILN_ERR_UNAVAILABLE;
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
                    kmr::Skeleton any{};
                    if (pieces) {  // whether it fits depends on the piece itself: asked at the swap
                        if (kmr::skeleton(r.model_guid, &any) == KILN_ERR_NOT_FOUND) at->second.second = kUnknownModel;
                    } else if (!(at->second.first == row.model)) at->second.second = refusal(own, r.model_guid);
                }
            }
            row.own = at->second.first;
            row.refusal = at->second.second;
        }
        in.push_back(row);
    }
    if (const KilnResult rc = (pieces ? g_pieces : g_table).set(owner, in.data(), count, flags & ~kFixed); rc != KILN_OK) return rc;
    // world.ecs_read or the hook can go on another thread meanwhile, its clear done before these rows were stored
    if (!g_ready.load(std::memory_order_acquire)) {
        clear_tables();
        (void)sync_hook();
        return KILN_ERR_UNAVAILABLE;
    }
    if (!follow_table() || (pieces && !g_pieces_supported)) return KILN_ERR_UNAVAILABLE;
    return KILN_OK;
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
    const auto row_of = [&](Table& table) {
        return table.query(entity_id, &s) && (here != KILN_OK || Guid::of(templ) == s.templ);
    };
    if (row_of(g_table) || row_of(g_pieces)) {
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
