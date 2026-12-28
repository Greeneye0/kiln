// SPDX-License-Identifier: MIT
// gate: binder visuals (parts in mods' places: one client stage after render_equipment_models_ag2 that reads the character it just wrote, and makes, moves and removes Kiln's own render instances)
// gate: raw-function visuals/CreateInstance, RemoveInstances, AcquireModel, ReleaseModel, SelectEquipmentModel and body/Instance* (called from the render_equipment_models_ag2 AFTER stage on the client world's thread, where RenderScene is exclusively writable); preview/SubjectResolveReturn is a return address, and a call that faulted is looked up for the log
// Parts in mods' places (KilnVisualsApi.placed_part_defs / placed_parts / placed_part_state; the rules are in
// body_places_core.h). The game draws a character from 24 slots; Kiln draws up to one more model per mod's place beside
// them, with the same calls the game's equipment worker makes for its own (docs/re/character-editor-body.md):
//  - Stage: After the client program render_equipment_models_ag2, which has just written the character's RenderEquipment
//    (hidden slots, fits, pose) in this step. For each character with a list it creates, binds, places, colours and hides
//    Kiln's instances; only changes are sent, the transform every step. Kiln's instance handles are its own: the game's
//    RenderEquipment is only read.
//  - Client Pre, subscribed only while a character has a list or something of Kiln's is still up: follows the world (a new
//    world's renderer has none of the instances), puts the stage in while there is something to draw, and notes which
//    characters are the player's own in first person (PlayerInput, which only the own character has on a client).
// A dedicated server draws nothing: it accepts every call. Not seen in a real client yet.
#include "body_places.h"

#include <atomic>
#include <cstdarg>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <map>
#include <mutex>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

#include "body_places_core.h"
#include "bone_layer.h"
#include "body_regions.h"
#include "game_functions/content.g.h"
#include "game_functions/visuals.g.h"
#include "kiln_game_enum.hpp"
#include "own_pose.h"
#include "preview_parts.h"
#include "seh.h"
#include "services/kiln_caps.h"
#include "services/kiln_world.h"
#include "../owner_retire.h"

namespace gf = kiln::gate::functions;

namespace kpl {

struct PreviewItems {
    std::map<std::pair<uint32_t, uint32_t>, Guid> models;
};

namespace {

constexpr char kCap[] = "visuals.body_places";
constexpr char kProgram[] = "render_equipment_models_ag2";
constexpr uintptr_t kMinUser = 0x10000;  // kiln-game-value: not a game value: Win64 null-guard page floor
// kiln-game-value: not a game value: new instances one step may make (kiln.world takes a stage out that needs over 1 ms
// on ten slices in a row), Pre steps between checks of the stage, refused wraps before Kiln gives up
constexpr int kMakesPerStep = 4, kCheckEvery = 30, kWrapTries = 5;
// kiln-game-value: not a game value: the engine's render transform as create, move and teleport take it (3 x i64 position,
// 4 x float rotation, 3 x float scale, padding), checked against the reflected size of RenderTransform.transform
constexpr uint32_t kTransformBytes = 56;
// kiln-game-value: not a game value: bytes for SelectEquipmentModel's result (a GUID and an ok byte at body_masks/result.ok_off)
constexpr uint32_t kSelectResult = 64;
constexpr size_t kMaxSaid = 32;  // kiln-game-value: not a game value: log lines about models that did not load

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnCapsApi* g_caps = nullptr;
const KilnWorldApi* g_world = nullptr;

// ---- the game's calls (sigdb). Every one takes the scene renderer ([RenderScene + body/render.instances]). ----
struct Span {
    const void* data;
    uint64_t count;
};
struct Calls {
    uint32_t (*create)(void* renderer, const uint8_t* guid, const void* transform) = nullptr;
    void (*remove)(void* renderer, const Span* handles) = nullptr;
    void (*bind)(void* renderer, const Span* handles, uint32_t pose) = nullptr;
    void (*place)(void* renderer, const Span* handles, const Span* transforms) = nullptr;
    void (*teleport)(void* renderer, const Span* handles, const Span* transforms) = nullptr;
    void (*color)(void* renderer, uint32_t handle, uint8_t index, uint32_t value) = nullptr;
    void (*gradient)(void* renderer, uint32_t handle, uint32_t texture) = nullptr;
    void (*visible)(void* renderer, const Span* handles, uint32_t views, bool visible) = nullptr;
    void* (*acquire)(void* models, const uint8_t* guid) = nullptr;
    void (*release)(void* models, void* model) = nullptr;
    void* (*select)(void* result, const void* item, uint32_t blend, uint8_t slot) = nullptr;
} g_calls;

// Where render_equipment_models_ag2's resolve returns to (preview/SubjectResolveReturn); 0: not known, any resolve counts.
uintptr_t g_program_resolve = 0;
thread_local uintptr_t t_resolve = 0;  // the resolve this thread is in (places_caller)

// sigdb constants (features visuals.body_places, visuals.creature_model_loading).
struct Constants {
    uint32_t renderer, models, model_ready, model_mesh, meshes, stride, entries, generation, loads, waiting, error;
    uint32_t select_ok;
} g_cst;
bool g_can_wait = false;   // the loading fields are known: a new model is swapped in once it is loaded
bool g_can_select = false;  // parts that take the item's own model

// kiln.types' layouts (written once by the Pre before g_layout_ok; the stage reads them after it).
struct Layout {
    uint32_t handles, colors, hide, raw_hide, blend, pose, equipment_end;
    uint32_t transform, teleported, hair_color, beard_color;
    uint32_t input_size, input_mask;
    uint16_t first_person;  // 0: the flag isn't known; parts "not in first person" are drawn then
    uint32_t last_models;   // the model each slot draws (24 GUIDs); 0: not known, no region is hidden
    uint32_t body_last;     // the last slot of a body part
} g_lay{};
std::atomic<bool> g_layout_ok{false};
bool g_layout_tried = false;  // Pre only

// The program's lists (written by the Pre before it asks for the wrap).
struct Slot {
    int32_t list = -1, at = -1;
};
struct Slots {
    Slot equipment, transform, teleport, setup, scene, gradients, items;
} g_slots;

std::atomic<bool> g_ready{false};   // on: calls are taken and the stage may draw
std::atomic<bool> g_server{false};  // calls are taken, nothing is drawn
bool g_note_said = false;           // Pre only

Table& g_table = *new Table();  // never destroyed: the program's threads may outlive the plugin's statics

// Everything the stage keeps, under g_stage_mu (shared with the client Pre tick; stage slices must run on the client world thread).
std::mutex g_stage_mu;
std::atomic<bool> g_off_thread{false};
Runner& g_runner = *new Runner();
std::vector<std::pair<const void*, void*>> g_leftover;  // model references of a world that went, with their manager
std::map<std::pair<uint32_t, uint32_t>, Guid> g_item_models;  // (item, fits) -> the item's own model (zero: none)
std::map<uint32_t, uint64_t> g_raised;  // characters whose slots carry a region's shape (body_regions.cpp) -> g_steps then
uint64_t g_steps = 0;                   // steps the stage began
std::map<std::pair<uint32_t, uint32_t>, std::pair<uint32_t, Guid>> g_failed_said;  // (item, place) -> character and model that failed
bool g_full_said = false;
std::atomic<bool> g_defs_changed{false};
void* g_models_seen = nullptr;
int g_makes = 0;

std::mutex g_added_mu;
std::map<uint32_t, uint32_t> g_added;  // by character: the slots only its parts hide (places_added)

std::mutex g_first_mu;
std::vector<uint32_t> g_first;  // characters in first person, ascending

KilnHandle g_wrap = 0;  // Pre and unload only
std::mutex g_sync_mu;  // the two below
KilnHandle g_pre_sub = 0;
bool g_posted = false;  // sync_pre waits for the client world's next step
uint64_t g_session = 0, g_pre = 0;
int g_wrap_tries = 0;

KilnStr ks(const char* s) { return KilnStr{s, s ? std::strlen(s) : 0}; }

void logf(int level, const char* fmt, ...) {
    if (!g_api || !g_api->log) return;
    char buf[384];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n > 0) g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n) < sizeof buf ? static_cast<size_t>(n) : sizeof buf - 1});
}

void report(uint32_t state, uint32_t reason, const char* text) {
    if (g_caps && g_caps->report) g_caps->report(g_owner, ks(kCap), state, reason, ks(text));
}

void fail(const char* why) {
    if (!g_ready.exchange(false)) return;
    logf(KILN_LOG_WARN, "visuals: parts in mods' places are not drawn here: %s", why);
    report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
    kbr::regions_fail(why);  // this stage raises their shapes too
}

template <class T>
bool read(uintptr_t at, T* out) {
    return at >= kMinUser && kvis::seh::copy_in(at, out, sizeof *out);
}
uintptr_t pointer(uintptr_t at) {
    uintptr_t p = 0;
    return read(at, &p) && p >= kMinUser ? p : 0;
}

// ---- the game, as Runner sees it (only inside the stage) ----
struct Live {
    const void* scene = nullptr;
    bool joint(uint32_t pose, uint32_t index, float* matrix) {
        return kbl::joint_matrix(scene, pose, index, matrix);
    }
    void* renderer = nullptr;
    void* models = nullptr;
    const void* gradients = nullptr;
    const void* items = nullptr;
    const char* faulted = nullptr;  // the game's call that faulted: no other is made after it
    bool in_world = true;  // false: the figure of the character preview
    const PreviewItems* resolved = nullptr;
    kvis::seh::Fault fault;

    template <class F>
    void call(const char* name, F&& f) {
        if (!faulted && !kvis::seh::guarded(f, &fault)) faulted = name;
    }

    const void* acquire(const Guid& g) {
        if (!models) return nullptr;
        uint8_t bytes[16];
        g.put(bytes);
        void* out = nullptr;
        call("AcquireModel", [&] { out = g_calls.acquire(models, bytes); });
        return out;
    }
    void release(const void* model) {
        if (models && model) call("ReleaseModel", [&] { g_calls.release(models, const_cast<void*>(model)); });
    }
    // The same tests the mesh loader's upload loop makes before it takes an entry (creature_model.cpp): no load running,
    // no error and not in its waiting set.
    bool ready(const void* model, bool* failed) {
        *failed = false;
        if (!g_can_wait) return true;
        const auto m = reinterpret_cast<uintptr_t>(model);
        uint8_t set_up = 0;
        uint32_t mesh = 0;
        if (!read(m + g_cst.model_ready, &set_up) || set_up != 1 || !read(m + g_cst.model_mesh, &mesh)) return false;
        if (!mesh) return true;  // no mesh of its own: nothing to wait for
        const uintptr_t loader = pointer(reinterpret_cast<uintptr_t>(models) + g_cst.meshes);
        // The handle's low word can address more slots than the loader owns. The waiting set counts bits.
        const uint32_t index = mesh & 0xffffu;
        Span entries{}, waiting{};
        if (!loader || !read(loader + g_cst.entries, &entries) || index >= entries.count ||
            reinterpret_cast<uintptr_t>(entries.data) < kMinUser)
            return false;
        const uintptr_t entry = reinterpret_cast<uintptr_t>(entries.data) + static_cast<uintptr_t>(index) * g_cst.stride;
        uint8_t generation = 0, loads = 0, error = 0;
        if (!read(entry + g_cst.generation, &generation) || generation != (mesh >> 16) ||
            !read(entry + g_cst.loads, &loads) || !read(entry + g_cst.error, &error))
            return false;
        if (error) {
            *failed = true;
            return false;
        }
        uint64_t word = 0;
        if (!read(loader + g_cst.waiting, &waiting) || index >= waiting.count ||
            reinterpret_cast<uintptr_t>(waiting.data) < kMinUser ||
            !read(reinterpret_cast<uintptr_t>(waiting.data) + (index >> 6) * sizeof word, &word))
            return false;
        return !loads && !(word >> (index & 63) & 1);
    }
    // A preview Update is a step of its own and can run between two slices of one world step.
    int preview_makes = 0;
    int& makes() { return in_world ? g_makes : preview_makes; }
    bool may_make() { return !faulted && makes() < kMakesPerStep; }
    uint32_t create(const Guid& g, const void* transform) {
        if (faulted) return 0;
        ++makes();
        uint8_t bytes[16];
        g.put(bytes);
        uint32_t h = 0;
        call("CreateInstance", [&] { h = g_calls.create(renderer, bytes, transform); });
        return h;
    }
    void remove(uint32_t h) {
        const Span one{&h, 1};
        call("RemoveInstances", [&] { g_calls.remove(renderer, &one); });
    }
    void bind(uint32_t h, uint32_t pose) {
        const Span one{&h, 1};
        call("InstanceBindPose", [&] { g_calls.bind(renderer, &one, pose); });
    }
    void place(uint32_t h, const void* transform, bool teleport) {
        const Span one{&h, 1}, at{transform, 1};
        call(teleport ? "InstanceTeleport" : "InstanceSetTransforms",
             [&] { (teleport ? g_calls.teleport : g_calls.place)(renderer, &one, &at); });
    }
    void color(uint32_t h, uint32_t index, uint32_t value) {
        call("InstanceSetColor", [&] { g_calls.color(renderer, h, static_cast<uint8_t>(index), value); });
    }
    void gradient(uint32_t h, uint32_t texture) {
        call("InstanceSetGradient", [&] { g_calls.gradient(renderer, h, texture); });
    }
    void visible(uint32_t h, bool visible) {
        const Span one{&h, 1};
        call("InstanceSetVisibility", [&] { g_calls.visible(renderer, &one, kAllHidden, visible); });  // every view, as the game asks
    }
    // A mod's own bones have their pose in the world's scene only.
    uint32_t pose_for(uint32_t entity, uint32_t set) { return in_world ? kop::pose_for(entity, set) : 0; }
    // The model the item names for a character with these fits. The game answers only for the item's own slot, which is
    // found by asking.
    bool item_model(uint32_t item, uint32_t blend, Guid* out) {
        if (faulted) return false;
        const auto key = std::make_pair(item, blend);
        if (!in_world && !resolved) return false;
        const auto& cache = in_world ? g_item_models : resolved->models;
        if (const auto known = cache.find(key); known != cache.end()) {
            *out = known->second;
            return !out->zero();
        }
        if (!in_world || !select_model(item, blend, out)) return false;
        g_item_models.emplace(key, *out);
        return !out->zero();
    }
    bool select_model(uint32_t item, uint32_t blend, Guid* out) {
        if (!g_can_select || !items) return false;
        const auto found = gf::content::itemRegistryFind::call(g_owner, item, const_cast<void*>(items));
        if (!found.ok() || !found.value) return false;  // the item isn't there (yet): asked again
        Guid model;
        for (uint8_t slot = 0; slot < kSlots; ++slot) {
            alignas(8) uint8_t result[kSelectResult]{};
            call("SelectEquipmentModel", [&] { g_calls.select(result, found.value, blend, slot); });
            if (faulted) return false;
            if (!result[g_cst.select_ok]) continue;
            model = Guid::of(result);
            break;
        }
        *out = model;
        return true;
    }
};

uint32_t gradient_of(const void* registry, uint32_t color) {
    if (!registry || !color) return 0;
    const auto r = gf::visuals::gradientLookup::call(g_owner, registry, color);
    return r.ok() ? r.value : 0u;
}

bool first_person(uint32_t entity) {
    std::lock_guard lock(g_first_mu);
    return std::binary_search(g_first.begin(), g_first.end(), entity);
}

// ---- the stage ----
struct Pass {
    KilnGameSlice* slice;
    const Plan* plan;
    uint32_t left;  // characters with a list still to come in this slice
    bool begin;     // this step hasn't begun
    Live game;
    bool have_scene = false;
};

void* slot(Pass& p, const uint64_t* iter, const Slot& s, uint32_t* size) {
    uint8_t writable = 0;
    *size = 0;
    return s.at < 0 ? nullptr : g_world->game_slice_slot(p.slice, iter, s.list, s.at, size, &writable);
}

// The slots of the character that only its parts hide.
uint32_t added_of(uint32_t entity) {
    std::lock_guard lock(g_added_mu);
    const auto i = g_added.find(entity);
    return i == g_added.end() ? 0 : i->second;
}

// The renderer and the registries hang off the program's singletons: read with the first row.
bool scene_of(Pass& p, const uint64_t* iter) {
    uint32_t size = 0;
    const auto scene = reinterpret_cast<uintptr_t>(slot(p, iter, g_slots.scene, &size));
    const uintptr_t renderer = scene ? pointer(scene + g_cst.renderer) : 0;
    if (!renderer) return false;
    p.game.renderer = reinterpret_cast<void*>(renderer);
    p.game.scene = reinterpret_cast<const void*>(scene);
    p.game.models = reinterpret_cast<void*>(pointer(renderer + g_cst.models));
    p.game.gradients = slot(p, iter, g_slots.gradients, &size);
    p.game.items = slot(p, iter, g_slots.items, &size);
    g_models_seen = p.game.models;
    p.have_scene = true;
    return true;
}

bool character_of(Pass& p, const uint64_t* iter, const PlanEntity& planned, Character* c) {
    uint32_t size = 0;
    const auto equipment = reinterpret_cast<uintptr_t>(slot(p, iter, g_slots.equipment, &size));
    if (!equipment || size < g_lay.equipment_end) return false;
    const auto transform = reinterpret_cast<const uint8_t*>(slot(p, iter, g_slots.transform, &size));
    if (!transform || size < g_lay.transform + kTransformBytes) return false;
    c->entity = planned.entity;
    c->transform = transform + g_lay.transform;
    const auto teleport = reinterpret_cast<uintptr_t>(slot(p, iter, g_slots.teleport, &size));
    uint8_t jumped = 0;
    c->teleport = teleport && size > g_lay.teleported && read(teleport + g_lay.teleported, &jumped) && jumped != 0;
    if (!kvis::seh::copy_in(equipment + g_lay.handles, c->handles, sizeof c->handles) ||
        !read(equipment + g_lay.hide, &c->hide) || !read(equipment + g_lay.raw_hide, &c->raw_hide) ||
        !read(equipment + g_lay.blend, &c->blend) || !read(equipment + g_lay.pose, &c->pose))
        return false;
    if (planned.hides) {
        const uint32_t added = added_of(planned.entity);
        c->raw_hide &= ~added;
        if (c->hide != kAllHidden) c->hide &= ~added;
    }
    // the character's own skin, eyebrow and eye colour: what the game gave the body parts of this character
    uint32_t body = 0;
    for (uint32_t s = 0; s <= g_lay.body_last; ++s)  // BodyPart_Head is the first slot, BodyPart_Feet the last body one
        if (c->handles[s]) {
            body = s;
            break;
        }
    if (!kvis::seh::copy_in(equipment + g_lay.colors + body * sizeof c->colors, c->colors, sizeof c->colors)) return false;
    uint32_t wants = 0;
    for (const PlanPart& part : planned.parts)
        if (part.def) wants |= part.def->flags;
    if (wants & (kHairGradient | kBeardGradient)) {
        const auto setup = reinterpret_cast<uintptr_t>(slot(p, iter, g_slots.setup, &size));
        uint32_t color = 0;
        if (setup && size >= g_lay.hair_color + sizeof color && read(setup + g_lay.hair_color, &color))
            c->hair_gradient = gradient_of(p.game.gradients, color);
        if (setup && size >= g_lay.beard_color + sizeof color && read(setup + g_lay.beard_color, &color))
            c->beard_gradient = gradient_of(p.game.gradients, color);
    }
    c->own_first_person = first_person(planned.entity);
    return true;
}

// A part that can't be drawn says so once, and once that it is drawn after all: its author sees nothing else of it.
void say_missing(uint32_t entity, const std::vector<Seen>& rows) {
    for (const Seen& r : rows) {
        if (r.state == kSceneFull && !g_full_said) {
            g_full_said = true;
            logf(KILN_LOG_WARN, "visuals: item %u in place %u is not drawn on character %u: the game has no room for one more "
                                "model now. Kiln tries again; other parts can miss for the same reason", r.item, r.place, entity);
        }
        if (r.state == kDrawn && !g_failed_said.empty()) {
            const auto said = g_failed_said.find({r.item, r.place});
            if (said != g_failed_said.end() && said->second == std::pair(entity, r.model)) {
                said->second.first = 0;  // recovery said once
                logf(KILN_LOG_INFO, "visuals: item %u in place %u is drawn on character %u now", r.item, r.place, entity);
            }
        }
        if (!r.failed || g_failed_said.size() >= kMaxSaid || !g_failed_said.emplace(std::pair(r.item, r.place), std::pair(entity, r.model)).second)
            continue;
        uint8_t bytes[16];
        r.model.put(bytes);
        char model[33];
        for (int i = 0; i < 16; ++i) std::snprintf(model + i * 2, 3, "%02x", bytes[i]);
        logf(KILN_LOG_WARN, "visuals: item %u in place %u is not drawn now: its model %s is not in this game or has not "
                            "loaded. Kiln keeps trying", r.item, r.place, model);
    }
}

// Hidden regions: the character's own, and those of every part drawn on it now (`rows`: the step's, one for each part),
// raised on the slots' instances (the game's own list of the step is already on them). A character that wants none any
// more has Kiln's shapes taken off.
void hide_regions(Pass& p, const uint64_t* iter, const PlanEntity* planned, const std::vector<Seen>* rows, uint32_t entity) {
    if (!g_lay.last_models) return;
    std::vector<Guid> wanted;
    if (planned) {
        wanted = planned->regions;
        for (size_t i = 0; rows && i < rows->size() && i < planned->parts.size(); ++i)
            if (const Def* def = planned->parts[i].def.get(); def && (*rows)[i].state == kDrawn)
                wanted.insert(wanted.end(), def->regions.begin(), def->regions.end());
    }
    if (wanted.empty() && !g_raised.count(entity)) return;
    uint32_t size = 0;
    const auto equipment = reinterpret_cast<uintptr_t>(slot(p, iter, g_slots.equipment, &size));
    uint32_t handles[kSlots]{};
    uint8_t models[kSlots][16]{};
    if (!equipment || size < g_lay.equipment_end || !kvis::seh::copy_in(equipment + g_lay.handles, handles, sizeof handles) ||
        !kvis::seh::copy_in(equipment + g_lay.last_models, models, sizeof models))
        return;
    bool carried = false;
    for (uint32_t i = 0; i < kSlots; ++i)
        if (handles[i] && !p.game.faulted)
            carried |= kbr::regions_apply(p.game.renderer, handles[i], models[i], wanted, &p.game.faulted, &p.game.fault);
    if (carried)
        g_raised[entity] = g_steps;
    else
        g_raised.erase(entity);
}

// Which of the game's calls faulted, on what, and how far from the call's start: enough to find the instruction.
void say_fault(char (&out)[160], const Live& game) {
    const char* const prefix = std::strncmp(game.faulted, "Instance", 8) ? "visuals/" : "body/";
    char symbol[64];
    std::snprintf(symbol, sizeof symbol, "%s%s", prefix, game.faulted);
    uintptr_t start = 0;
    if (g_api->symbol(ks(symbol), &start) != KILN_OK) start = 0;
    const auto at = static_cast<long long>(game.fault.at - start);
    std::snprintf(out, sizeof out, "the game's %s faulted (0x%08x, %s0x%llx from its start)", game.faulted, game.fault.code,
                  at < 0 ? "-" : "+", static_cast<unsigned long long>(at < 0 ? -at : at));
}

uint32_t KILN_CALL stage_entity(uint64_t* iter, uint32_t, KilnEntity entity, void* user) {
    Pass& p = *static_cast<Pass*>(user);
    if (!p.have_scene) {
        if (!scene_of(p, iter)) return 1;
        for (const auto& [model, manager] : g_leftover)
            if (manager == p.game.models) p.game.release(model);
        g_leftover.clear();
        if (p.game.faulted) return 1;
        if (p.begin) {
            if (g_defs_changed.exchange(false)) {
                g_item_models.clear();
                g_runner.try_again();
            }
            g_runner.begin(p.slice->step, p.plan, p.game);
            if (p.game.faulted) return 1;
            // a character that went away with its region hidden: its slots went with it
            ++g_steps;
            std::erase_if(g_raised, [](const auto& r) { return r.second + 1 < g_steps; });
        }
    }
    const PlanEntity* planned = p.plan ? p.plan->find(entity) : nullptr;
    if (planned || g_raised.count(entity)) {
        if (p.left) --p.left;
        Character c;
        const std::vector<Seen>* rows = nullptr;
        if (planned && character_of(p, iter, *planned, &c)) {
            rows = &g_runner.step(*planned, c, p.game);
            if (p.game.faulted) return 1;
            say_missing(entity, *rows);
        }
        if (kbr::regions_active()) hide_regions(p, iter, planned, rows, entity);
    }
    return p.game.faulted || p.left == 0;
}

void KILN_CALL on_stage(KilnGameSlice* slice, void*) {
    if (!g_ready.load(std::memory_order_acquire) || !g_layout_ok.load(std::memory_order_acquire) || !slice ||
        slice->world_kind != KILN_WORLD_CLIENT || !slice->count || !slice->entity_ids)
        return;
    // render_equipment_models_ag2 is pinned (flags 0x601, sys_write RenderScene, sys_write_parallel 0); the 10
    // renderer/model calls are lock-free and must only run on the client world's thread.
    if (!slice->thread_is_world) {
        if (!g_off_thread.exchange(true))
            logf(KILN_LOG_WARN, "visuals: render_equipment_models_ag2 ran off the client world's thread here; "
                                "parts in mods' places stay off");
        return;
    }
    char faulted[160] = "";
    {
        std::lock_guard lock(g_stage_mu);
        const std::shared_ptr<const Plan> plan = g_table.plan();
        if (!plan && !g_runner.instances() && g_raised.empty() && g_leftover.empty()) return;
        Pass pass{slice, plan.get(), 0, !g_runner.begun(slice->step), {}};
        // most slices hold no character with a list: the ids are looked at before the program's iterator is set up
        const auto* ids = reinterpret_cast<const uint8_t*>(slice->entity_ids);
        for (uint32_t i = 0; (plan || !g_raised.empty()) && i < slice->count; ++i) {
            uint32_t id = 0;
            std::memcpy(&id, ids + size_t{i} * slice->entity_stride, sizeof id);
            pass.left += (plan && plan->find(id)) || g_raised.count(id);
        }
        if (!pass.left && !pass.begin && g_leftover.empty()) return;
        if (pass.begin) g_makes = 0;
        (void)g_world->game_slice_iterate(slice, &stage_entity, &pass);
        if (pass.game.faulted) say_fault(faulted, pass.game);
    }
    if (*faulted) fail(faulted);
}

// ---- the client world's Pre (main thread) ----
void resolve_layout() {
    if (g_layout_tried) return;
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t) return;  // kiln.types loads after some services: asked again next step
    g_layout_tried = true;
    bool ok = true;
    const auto need = [&](const char* type, const char* name, uint32_t bytes, uint32_t* out) {
        uint64_t offset = 0;
        uint32_t size = 0;
        if (!kiln::game_enum::field(t, type, name, &offset, &size) || size != bytes) ok = false;
        *out = static_cast<uint32_t>(offset);
    };
    Layout l{};
    constexpr const char* kEquipment = "keen::ecs::RenderEquipment";
    // kiln-game-value: kiln.types keen::ecs::RenderEquipment: 24 handles (u32), 24 x 3 colours (u32), the masks and the pose handle
    need(kEquipment, "modelHandles", kSlots * 4, &l.handles);
    need(kEquipment, "colors", kSlots * 12, &l.colors);
    need(kEquipment, "hideMask", 4, &l.hide);
    need(kEquipment, "uiHideMask", 4, &l.raw_hide);
    need(kEquipment, "blendShapeMask", 4, &l.blend);
    need(kEquipment, "renderPoseHandle", 4, &l.pose);
    need("keen::ecs::RenderTransform", "transform", kTransformBytes, &l.transform);
    need("keen::ecs::RenderTeleportCount", "wasTeleported", 1, &l.teleported);
    need("keen::ecs::CharacterSetup", "hairColorId", 4, &l.hair_color);
    need("keen::ecs::CharacterSetup", "beardColorId", 4, &l.beard_color);
    l.equipment_end = kiln::game_enum::type_size(t, kEquipment);
    const int64_t feet = kiln::game_enum::value(t, "keen::VisualEquippedItems", "BodyPart_Feet");
    if (feet < 0 || feet >= static_cast<int64_t>(kSlots)) ok = false;
    l.body_last = static_cast<uint32_t>(feet);
    if (!ok || !l.equipment_end) {
        fail("the game's reflection does not have RenderEquipment, RenderTransform, RenderTeleportCount and CharacterSetup "
             "as Kiln knows them on this build");
        return;
    }
    // first person is a part's own wish: without the flag, such parts are drawn
    uint64_t client = 0, mask = 0;
    uint32_t client_size = 0, mask_size = 0;
    const uint64_t bit = kiln::game_enum::bit(t, "keen::ecs::ClientPlayerFlags", "IsInFirstPerson", 16);
    l.input_size = kiln::game_enum::type_size(t, "keen::ecs::PlayerInput");
    if (bit && l.input_size && kiln::game_enum::field(t, "keen::ecs::PlayerInput", "fromClient", &client, &client_size) &&
        kiln::game_enum::field(t, "keen::ecs::ClientPlayerInputData", "mask", &mask, &mask_size) && mask_size == 2 &&  // kiln-game-value: kiln.types keen::ecs::ClientPlayerInputData.mask: read as a u16
        client + mask + 2 <= l.input_size) {
        l.input_mask = static_cast<uint32_t>(client + mask);
        l.first_person = static_cast<uint16_t>(bit);
    }
    // hidden regions need to know which model each slot draws; parts are drawn without it
    uint64_t last = 0;
    uint32_t last_size = 0;
    if (kiln::game_enum::field(t, kEquipment, "lastModels", &last, &last_size) && last_size == kSlots * 16)
        l.last_models = static_cast<uint32_t>(last);
    else
        kbr::regions_fail("the game's reflection does not have RenderEquipment.lastModels as Kiln knows it on this build");
    g_lay = l;
    g_layout_ok.store(true, std::memory_order_release);
}

constexpr uint32_t ecs_hash(std::string_view name) {  // a component's number: FNV-1a 32 of its qualified name
    uint32_t h = 0x811c9dc5u;
    for (const char c : std::string_view("keen::ecs::")) h = (h ^ static_cast<uint8_t>(c)) * 0x01000193u;
    for (const char c : name) h = (h ^ static_cast<uint8_t>(c)) * 0x01000193u;
    return h;
}

// Which characters with a part "not in first person" are the player's own in first person now.
void watch_first_person() {
    static std::vector<uint8_t> input;  // Pre only
    std::vector<uint32_t> now;
    const std::shared_ptr<const Plan> plan = g_table.plan();
    const bool can = plan && g_lay.first_person && g_world->entity_open && g_world->ecs_snapshot;
    for (size_t i = 0; can && i < plan->list.size(); ++i) {
        const PlanEntity& e = plan->list[i];
        bool wants = false;
        for (const PlanPart& p : e.parts) wants |= !p.part.rigid.model.zero() || (p.def && (p.def->flags & kNotFirstPerson));
        if (!wants) continue;
        KilnObjectRef ref{};
        ref.size = sizeof ref;
        if (g_world->entity_open(g_owner, g_owner, KILN_WORLD_CLIENT, g_session, e.entity, &ref) != KILN_OK) continue;
        input.resize(g_lay.input_size);
        uint32_t n = 0;
        uint16_t mask = 0;
        if (g_world->ecs_snapshot(g_owner, &ref, ecs_hash("PlayerInput"), input.data(), g_lay.input_size, &n) != KILN_OK ||
            n < g_lay.input_mask + sizeof mask)
            continue;  // another player's character: only the own one has its input here
        std::memcpy(&mask, input.data() + g_lay.input_mask, sizeof mask);
        if (mask & g_lay.first_person) now.push_back(e.entity);
    }
    std::lock_guard lock(g_first_mu);
    g_first = std::move(now);
}

bool slot_of(int32_t program, int32_t list, std::string_view name, Slot* out) {
    KilnStr names[32]{};
    const int32_t n = g_world->game_program_list(KILN_WORLD_CLIENT, program, list, names, 32);
    for (int32_t i = 0; i < n && i < 32; ++i) {
        std::string_view have(names[i].ptr, names[i].len);
        if (const size_t at = have.rfind("::"); at != std::string_view::npos) have.remove_prefix(at + 2);
        if (have == name) {
            *out = {list, i};
            return true;
        }
    }
    return false;
}

// A singleton can sit in either list, as the program asks for it.
bool singleton(int32_t program, std::string_view name, Slot* out) {
    return slot_of(program, KILN_GAME_LIST_SYS_READ, name, out) || slot_of(program, KILN_GAME_LIST_SYS_WRITE, name, out);
}

// A wing is an independent, unskinned entity. The game just moved its model and still owns the scene for
// writing. Submit a copy of this row's transform, only for the glider template and its actual player parent.
struct Wing {
    Guid model_template;
    kbc::Quat turn;
};
using WingList = std::map<uint32_t, Wing>;
struct WingOwner {
    KilnOwner owner;
    WingList rows;
};
std::mutex g_wing_mu;
std::vector<WingOwner> g_wing_owners;
std::shared_ptr<const WingList> g_wings;
std::atomic<bool> g_wings_wanted{false};
KilnHandle g_wing_wrap = 0;
Slot g_wing_component, g_wing_at, g_wing_scene;

KilnResult replace_wings(KilnOwner owner, WingList rows) {
    std::lock_guard lock(g_wing_mu);
    if (!rows.empty() && kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (!owner) g_wing_owners.clear();
    const auto removed = std::erase_if(g_wing_owners, [owner](const WingOwner& w) { return w.owner == owner; });
    if (!removed && owner && rows.empty()) return KILN_OK;
    if (!rows.empty()) g_wing_owners.push_back({owner, std::move(rows)});
    auto next = std::make_shared<WingList>();
    for (const auto& w : g_wing_owners)
        for (const auto& [player, wing] : w.rows) (*next)[player] = wing;
    g_wings = next->empty() ? nullptr : std::move(next);
    g_wings_wanted.store(g_wings != nullptr, std::memory_order_release);
    return KILN_OK;
}

struct WingPass {
    Pass p;
    const WingList& wings;
};

uint32_t KILN_CALL move_wing(uint64_t* iter, uint32_t, KilnEntity entity, void* user) {
    if (entity <= 1023) return 0;
    auto& pass = *static_cast<WingPass*>(user);
    auto& p = pass.p;
    KilnObjectRef ref{};
    ref.size = sizeof ref;
    if (g_world->entity_open(g_owner, g_owner, KILN_WORLD_CLIENT, g_session, entity, &ref) != KILN_OK) return 0;
    // generation is record.parent in this world (as in creature_attachments.cpp). No match by proximity.
    const auto found = pass.wings.find(ref.generation);
    uint8_t guid[16]{};
    if (found == pass.wings.end() || g_world->ecs_template_uuid(g_owner, &ref, guid) != KILN_OK ||
        Guid::of(guid) != found->second.model_template) return 0;
    uint32_t size = 0, handle = 0;
    const auto component = reinterpret_cast<uintptr_t>(slot(p, iter, g_wing_component, &size));
    // ModelComponent starts with its instance handle (creature_model.cpp, move_model).
    if (size < sizeof handle || !read(component, &handle) || !handle) return 0;
    const auto transform = reinterpret_cast<uintptr_t>(slot(p, iter, g_wing_at, &size));
    alignas(16) Transform original{}, result{};
    if (!transform || size < g_lay.transform + sizeof original || !read(transform + g_lay.transform, &original) ||
        !turn_wing(original, found->second.turn, result)) return 0;
    const auto scene = reinterpret_cast<uintptr_t>(slot(p, iter, g_wing_scene, &size));
    if (!scene) return 0;
    p.game.renderer = reinterpret_cast<void*>(pointer(scene + g_cst.renderer));
    if (!p.game.renderer) return 0;
    p.game.place(handle, &result, false);
    return p.game.faulted != nullptr;
}

void KILN_CALL wing_stage(KilnGameSlice* slice, void*) {
    if (!g_ready.load(std::memory_order_acquire) || !slice || !slice->thread_is_world ||
        slice->world_kind != KILN_WORLD_CLIENT || !slice->count) return;
    std::shared_ptr<const WingList> rows;
    {
        std::lock_guard lock(g_wing_mu);
        rows = g_wings;
    }
    if (!rows) return;
    std::lock_guard lock(g_stage_mu);
    if (!g_session || g_world->game_world_session(KILN_WORLD_CLIENT) != g_session) return;
    WingPass pass{{slice, nullptr, 0, false, {}}, *rows};
    (void)g_world->game_slice_iterate(slice, &move_wing, &pass);
    if (pass.p.game.faulted) {
        char why[160]{};
        say_fault(why, pass.p.game);
        logf(KILN_LOG_WARN, "visuals: taking wing turns off: %s", why);
        (void)replace_wings(0, {});
    }
}

void sync_wings(bool wanted) {
    if (!wanted && g_wing_wrap) {
        (void)g_world->game_program_unwrap(g_wing_wrap);
        g_wing_wrap = 0;
    }
    if (!wanted || g_wing_wrap || !g_world->entity_open || !g_world->ecs_template_uuid) return;
    const auto program = g_world->game_program_find(KILN_WORLD_CLIENT, ks("move_model"));
    if (program < 0 || !slot_of(program, KILN_GAME_LIST_READ, "ModelComponent", &g_wing_component) ||
        !slot_of(program, KILN_GAME_LIST_READ, "RenderTransform", &g_wing_at) ||
        !slot_of(program, KILN_GAME_LIST_SYS_WRITE, "RenderScene", &g_wing_scene)) return;
    if (g_world->game_program_wrap(g_owner, KILN_WORLD_CLIENT, program, KILN_WRAP_AFTER, 0, &wing_stage, nullptr,
                                   &g_wing_wrap) != KILN_OK) g_wing_wrap = 0;
}

void unwrap() {
    if (g_wrap && g_world) (void)g_world->game_program_unwrap(g_wrap);
    g_wrap = 0;
}

void wrap() {
    const int32_t program = g_world->game_program_find(KILN_WORLD_CLIENT, ks(kProgram));
    if (program < 0) return;  // the client world's directory is not read yet
    Slots s;
    if (!slot_of(program, KILN_GAME_LIST_WRITE, "RenderEquipment", &s.equipment) ||
        !slot_of(program, KILN_GAME_LIST_READ, "RenderTransform", &s.transform) ||
        !slot_of(program, KILN_GAME_LIST_READ, "RenderTeleportCount", &s.teleport) || !singleton(program, "RenderScene", &s.scene)) {
        fail("the game's render_equipment_models_ag2 no longer has RenderEquipment, RenderTransform, RenderTeleportCount "
             "and RenderScene");
        return;
    }
    // without these, parts go without the hair and beard shading, or without the item's own model
    (void)slot_of(program, KILN_GAME_LIST_READ, "CharacterSetup", &s.setup);
    (void)singleton(program, "ColorGradientRegistry", &s.gradients);
    (void)singleton(program, "ItemRegistry", &s.items);
    g_slots = s;
    const KilnResult rc =
        g_world->game_program_wrap(g_owner, KILN_WORLD_CLIENT, program, KILN_WRAP_AFTER, 0, &on_stage, nullptr, &g_wrap);
    if (rc == KILN_OK) {
        g_wrap_tries = 0;
        return;
    }
    g_wrap = 0;
    if (rc == KILN_ERR_UNAVAILABLE)
        fail("kiln.world can't add to the client world's programs here (systems.wraps.client is off)");
    else if (++g_wrap_tries >= kWrapTries)
        fail("kiln.world did not take Kiln's stage on the game's program");
}

void check_wrap() {
    if (!g_wrap || !g_world->game_wrap_info) return;
    KilnGameWrapInfo w{};
    w.size = sizeof w;
    if (g_world->game_wrap_info(g_wrap, &w) != KILN_OK) return;
    if (w.state == KILN_WRAP_REFUSED || w.state == KILN_WRAP_REMOVED || w.disabled != KILN_WRAP_OK) {
        unwrap();
        fail("Kiln's stage on render_equipment_models_ag2 was stopped (kiln.log says why)");
    }
}

void sync_soon();

void KILN_CALL on_client_pre(const KilnTickInfo* tick, void*) {
    if (!tick || !g_ready.load(std::memory_order_acquire)) {
        sync_wings(false);
        unwrap();
        sync_soon();
        return;
    }
    ++g_pre;
    resolve_layout();
    if (!g_layout_ok.load(std::memory_order_relaxed)) return sync_soon();
    const uint64_t session = g_world->game_world_session(KILN_WORLD_CLIENT);
    size_t drawn = 0;
    bool has_leftover = false;
    {
        std::lock_guard lock(g_stage_mu);
        if (session != g_session) {  // another world: the old one's renderer took the instances with it
            g_session = session;
            g_runner.world_gone([](const void* model) { g_leftover.emplace_back(model, g_models_seen); });
            g_item_models.clear();
            g_raised.clear();
            std::lock_guard added(g_added_mu);
            g_added.clear();
        }
        drawn = g_runner.instances() + g_raised.size();
        has_leftover = !g_leftover.empty();
    }
    sync_wings(g_wings_wanted.load(std::memory_order_acquire));
    if (g_table.wanted() || drawn || has_leftover) {
        watch_first_person();
        if (!g_wrap) wrap();
    } else {
        unwrap();
        sync_soon();
    }
    if (g_pre % kCheckEvery == 0) {
        check_wrap();
        kbr::regions_refresh();
    }
    if (!g_note_said && g_wrap && drawn) {
        g_note_said = true;
        logf(KILN_LOG_INFO, "visuals: parts in mods' places drawn here");
    }
}

// Whether the Pre is needed: a character has a list, or the stage is still in to take things off.
bool pre_wanted() { return g_ready.load(std::memory_order_acquire) && (g_table.wanted() || g_wrap || g_wings_wanted || g_wing_wrap); }

// The client world's thread, between steps: the Pre is subscribed when the first list comes and gone after the last.
void KILN_CALL sync_pre(void*) {
    KilnResult rc = KILN_OK;
    {
        std::lock_guard lock(g_sync_mu);
        g_posted = false;
        const bool wanted = pre_wanted();
        if (wanted == (g_pre_sub != 0)) return;
        if (wanted) {
            rc = g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &g_pre_sub);
            if (rc != KILN_OK) g_pre_sub = 0;
        } else {
            (void)g_api->unsubscribe(g_pre_sub);
            g_pre_sub = 0;
        }
    }
    if (rc != KILN_OK) fail("the client world's tick could not be subscribed");
}

// Any thread, after the table changed, and the Pre itself once it has nothing left to do.
void sync_soon() {
    std::lock_guard lock(g_sync_mu);
    const bool wanted = g_ready.load(std::memory_order_acquire) && (g_table.wanted() || g_wings_wanted);
    if (g_posted || wanted == (g_pre_sub != 0)) return;
    g_posted = g_api->post_world(g_owner, KILN_WORLD_CLIENT, &sync_pre, nullptr) == KILN_OK;
}

// ---- setup ----
bool resolve() {
    if (!g_api->feature || !g_api->feature(ks("qualified/visuals.body_places")) || !g_api->symbol || !g_api->constant)
        return false;
    const auto sym = [](const char* name, auto* out) {
        uintptr_t at = 0;
        if (g_api->symbol(ks(name), &at) != KILN_OK || !at) return false;
        *out = reinterpret_cast<std::remove_pointer_t<decltype(out)>>(at);
        return true;
    };
    const auto cst = [](const char* name, uint32_t* out) {
        int64_t v = -1;
        if (g_api->constant(ks(name), &v) != KILN_OK || v < 0) return false;
        *out = static_cast<uint32_t>(v);
        return true;
    };
    const bool all = sym("visuals/CreateInstance", &g_calls.create) && sym("visuals/RemoveInstances", &g_calls.remove) &&
                     sym("visuals/AcquireModel", &g_calls.acquire) && sym("visuals/ReleaseModel", &g_calls.release) &&
                     sym("body/InstanceBindPose", &g_calls.bind) && sym("body/InstanceSetTransforms", &g_calls.place) &&
                     sym("body/InstanceTeleport", &g_calls.teleport) && sym("body/InstanceSetColor", &g_calls.color) &&
                     sym("body/InstanceSetGradient", &g_calls.gradient) && sym("body/InstanceSetVisibility", &g_calls.visible) &&
                     cst("body/render.instances", &g_cst.renderer) && cst("visuals/scene.models", &g_cst.models);
    if (!all) return false;
    g_can_wait = g_api->feature(ks("qualified/visuals.creature_model_loading")) &&
                 cst("visuals/model.ready", &g_cst.model_ready) && cst("visuals/model.mesh", &g_cst.model_mesh) &&
                 cst("visuals/models.meshes", &g_cst.meshes) && cst("visuals/meshes.stride", &g_cst.stride) &&
                 cst("visuals/meshes.entries", &g_cst.entries) && cst("visuals/meshes.generation", &g_cst.generation) &&
                 cst("visuals/meshes.loads", &g_cst.loads) && cst("visuals/meshes.waiting", &g_cst.waiting) &&
                 cst("visuals/meshes.error", &g_cst.error);
    (void)sym("preview/SubjectResolveReturn", &g_program_resolve);
    g_can_select = sym("visuals/SelectEquipmentModel", &g_calls.select) && cst("body_masks/result.ok_off", &g_cst.select_ok) &&
                   g_cst.select_ok >= 16 && g_cst.select_ok < kSelectResult && gf::content::itemRegistryFind::is_resolved();
    return true;
}

// ---- the figure of the game's character preview (preview_parts.cpp): the same rules on another scene, under g_stage_mu ----
struct Preview {
    Runner runner;
    Plan plan;               // one character, always under the same number
    uint64_t version = 0;    // of the table it was taken from
    uint64_t sequence = 0;
    uint32_t list = 0;
    uint64_t steps = 0;
    void* renderer = nullptr;
    void* models = nullptr;
    uint32_t pose = 0;
    bool raised = false;     // a slot carries a region's shape
    bool failed = false;     // only cleanup may call the renderer after a preview fault
};
Preview& g_preview = *new Preview();
std::atomic<bool> g_preview_defs_changed{false};

bool accepting() { return g_ready.load(std::memory_order_acquire) || g_server.load(std::memory_order_acquire); }

}  // namespace

void places_init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
}

void places_ready(const KilnCapsApi* caps, const KilnWorldApi* world) {
    g_caps = caps;
    if (g_api->size >= offsetof(KilnApi, side) + sizeof g_api->side && g_api->side && g_api->side() == KILN_SIDE_SERVER) {
        g_server.store(true, std::memory_order_release);
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client drawing only; a server accepts the calls");
        return;
    }
    if (caps && kiln_caps_held(caps, ks(kCap))) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "held by the client gate");
        return;
    }
    if (!resolve()) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
               "this game build's instance calls aren't verified");
        return;
    }
    if (!world || world->header.size < offsetof(KilnWorldApi, game_world_session) + sizeof world->game_world_session ||
        !world->game_world_session || !world->game_program_find || !world->game_program_list || !world->game_program_wrap ||
        !world->game_program_unwrap || !world->game_slice_iterate || !world->game_slice_slot || !g_api->subscribe_world_tick ||
        !g_api->unsubscribe || !g_api->post_world) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING,
               "kiln.world is missing or older than the client-world wraps");
        return;
    }
    g_world = world;
    g_ready.store(true, std::memory_order_release);
    report(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE,
           !g_can_wait    ? "a part's next model is swapped in before it is loaded on this build"
           : !g_can_select ? "parts that take the item's own model are not drawn on this build"
                           : "");
}

bool places_drawn() { return g_ready.load(std::memory_order_acquire); }

void places_retire(KilnOwner owner) {
    (void)replace_wings(owner, {});
    g_table.retire(owner);
    g_defs_changed.store(true);
    g_preview_defs_changed.store(true);
}

void places_unload() {
    g_ready.store(false, std::memory_order_release);
    g_server.store(false, std::memory_order_release);
    sync_wings(false);
    (void)replace_wings(0, {});
    unwrap();
    {
        std::lock_guard lock(g_sync_mu);
        if (g_pre_sub) (void)g_api->unsubscribe(g_pre_sub);
        g_pre_sub = 0;
    }
    g_table.clear();
    // Instances that are up stay until their world goes: the renderer is only touched from the program's own thread.
}

KilnResult KILN_CALL wings(KilnOwner owner, const KilnVisualsWing* rows, uint32_t count) {
    if (!owner || (count && !rows) || count > 1023) return KILN_ERR_INVALID_ARGUMENT;
    WingList next;
    for (uint32_t i = 0; i < count; ++i) {
        const auto& r = rows[i];
        const auto& q = r.rotation;
        const Wing wing{Guid::of(r.template_guid), {q[0], q[1], q[2], q[3]}};
        if (!r.player || r.player > 1023 || wing.model_template.zero() || !unit(wing.turn) ||
            !next.emplace(r.player, wing).second) return KILN_ERR_INVALID_ARGUMENT;
    }
    if (!accepting()) return KILN_ERR_UNAVAILABLE;
    if (g_server.load(std::memory_order_acquire)) return KILN_OK;
    const auto rc = replace_wings(owner, std::move(next));
    sync_soon();
    return rc;
}

bool places_masks_wanted() { return g_ready.load(std::memory_order_acquire) && g_table.masks_wanted(); }

void places_caller(uintptr_t return_address) { t_resolve = return_address; }

bool places_masks(uint32_t entity, uint32_t* hides, uint32_t* fits, void*) {
    if (g_program_resolve && t_resolve != g_program_resolve) return false;
    if (!g_ready.load(std::memory_order_acquire) || !g_table.masks(entity, hides, fits)) return false;
    if (*hides) {
        *hides &= g_runner.hides(entity);  // of the parts that are there; the fits always, a part's own variant can need them
        places_added(entity, 0, nullptr);  // until the resolve is done
    }
    return (*hides | *fits) != 0;
}

void places_added(uint32_t entity, uint32_t slots, void*) {
    std::lock_guard lock(g_added_mu);
    if (slots)
        g_added[entity] = slots;
    else
        g_added.erase(entity);
}

KilnResult KILN_CALL placed_part_defs(KilnOwner owner, const KilnVisualsPlacedPartDef* defs, uint32_t count,
                                      uint32_t row_size) {
    static_assert(KILN_VISUALS_PLACED_NOT_IN_FIRST_PERSON == int(kNotFirstPerson) &&
                  KILN_VISUALS_PLACED_HAIR_GRADIENT == int(kHairGradient) &&
                  KILN_VISUALS_PLACED_BEARD_GRADIENT == int(kBeardGradient));
    if (!owner || (count && (!defs || row_size < sizeof *defs)) || count > kMaxDefs) return KILN_ERR_INVALID_ARGUMENT;
    if (!accepting()) return KILN_ERR_UNAVAILABLE;
    if (count && kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    std::vector<Def> in;
    in.reserve(count);
    for (uint32_t i = 0; i < count; ++i) {
        KilnVisualsPlacedPartDef r{};
        std::memcpy(&r, reinterpret_cast<const uint8_t*>(defs) + size_t{i} * row_size, sizeof r);
        if (!r.item_id || !r.place_id || (r.flags & ~kDefFlags) || r.model_count > kMaxModels ||
            r.region_count > kMaxRegions || (r.model_count && !r.models) || (r.region_count && !r.regions))
            return KILN_ERR_INVALID_ARGUMENT;
        Def d;
        d.item = r.item_id;
        d.place = r.place_id;
        d.hidden_with = r.hidden_with;
        d.hidden_by = r.hidden_by;
        d.hidden_for = r.hidden_for;
        d.flags = r.flags;
        d.hides = r.hides;
        d.adds_fits = r.adds_fits;
        d.models.reserve(r.model_count);
        for (uint32_t m = 0; m < r.model_count; ++m)
            d.models.push_back({r.models[m].fits, Guid::of(r.models[m].model), r.models[m].bone_set});
        d.regions.reserve(r.region_count);
        for (uint32_t g = 0; g < r.region_count; ++g) d.regions.push_back(Guid::of(r.regions + size_t{g} * 16));
        in.push_back(std::move(d));
    }
    if (g_server.load(std::memory_order_acquire)) return KILN_OK;
    const KilnResult rc = g_table.set_defs(owner, std::move(in));
    g_defs_changed.store(true);
    g_preview_defs_changed.store(true);
    return rc;
}

KilnResult KILN_CALL placed_parts(KilnOwner owner, uint32_t entity, const KilnVisualsPlacedPart* parts, uint32_t count,
                                  uint32_t row_size, const uint8_t* regions, uint32_t region_count) {
    if (!owner || !entity || (count && (!parts || row_size < sizeof *parts)) || count > kMaxParts ||
        (region_count && !regions) || region_count > kMaxRegions)
        return KILN_ERR_INVALID_ARGUMENT;
    if (!accepting()) return KILN_ERR_UNAVAILABLE;
    if ((count || region_count) && kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    std::vector<Part> in;
    in.reserve(count);
    for (uint32_t i = 0; i < count; ++i) {
        KilnVisualsPlacedPart r{};
        std::memcpy(&r, reinterpret_cast<const uint8_t*>(parts) + size_t{i} * row_size, sizeof r);
        if (!r.place_id || !r.item_id) return KILN_ERR_INVALID_ARGUMENT;
        for (const Part& p : in)
            if (p.place == r.place_id) return KILN_ERR_INVALID_ARGUMENT;  // one part in a place
        in.push_back({r.place_id, r.item_id, r.flags, r.color0, r.color1, r.color2});
        if (r.flags & KILN_VISUALS_PLACED_RIGID) {
            KilnVisualsRigidPart x{};
            if (row_size < sizeof x) return KILN_ERR_INVALID_ARGUMENT;
            std::memcpy(&x, reinterpret_cast<const uint8_t*>(parts) + size_t{i} * row_size, sizeof x);
            auto& a = in.back().rigid;
            a = {Guid::of(x.model), x.joint, {x.offset[0], x.offset[1], x.offset[2]},
                 {x.rotation[0], x.rotation[1], x.rotation[2], x.rotation[3]}, x.scale};
            if (a.model.zero() || a.joint >= kbl::kJoints || !unit(a.turn) || !std::isfinite(a.scale) || a.scale <= 0 ||
                !std::isfinite(a.offset.x) || !std::isfinite(a.offset.y) || !std::isfinite(a.offset.z))
                return KILN_ERR_INVALID_ARGUMENT;
        }
    }
    std::vector<Guid> shapes;
    shapes.reserve(region_count);
    for (uint32_t i = 0; i < region_count; ++i) shapes.push_back(Guid::of(regions + size_t{i} * 16));
    if (g_server.load(std::memory_order_acquire)) return KILN_OK;
    const KilnResult rc = g_table.set_entity(owner, entity, std::move(in), std::move(shapes));
    sync_soon();
    return rc;
}

KilnResult KILN_CALL placed_part_state(uint32_t entity, KilnVisualsPlacedPartState* out, uint32_t capacity,
                                       uint32_t* count) {
    static_assert(KILN_VISUALS_PLACED_DRAWN == int(kDrawn) && KILN_VISUALS_PLACED_HIDDEN == int(kHidden) &&
                  KILN_VISUALS_PLACED_NOT_LOADED == int(kNotLoaded) && KILN_VISUALS_PLACED_NO_POSE == int(kNoPose) &&
                  KILN_VISUALS_PLACED_SCENE_FULL == int(kSceneFull) && KILN_VISUALS_PLACED_UNAVAILABLE == int(kUnavailable));
    if (!entity || !count || (capacity && !out)) return KILN_ERR_INVALID_ARGUMENT;
    *count = 0;
    if (!g_ready.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    // the list as it is now, each row with what the last drawn step found for that item in that place
    const std::shared_ptr<const Plan> plan = g_table.plan();
    const PlanEntity* planned = plan ? plan->find(entity) : nullptr;
    if (!planned) return KILN_OK;
    *count = static_cast<uint32_t>(planned->parts.size());
    if (capacity < *count) return KILN_ERR_BUFFER_TOO_SMALL;
    const std::vector<Seen> seen = g_runner.seen(entity);
    for (size_t i = 0; i < planned->parts.size(); ++i) {
        const Part& p = planned->parts[i].part;
        KilnVisualsPlacedPartState row{p.place, p.item, KILN_VISUALS_PLACED_NOT_LOADED, 0, {}};
        for (const Seen& s : seen)
            if (s.place == p.place && s.item == p.item) {
                row.state = s.state;
                row.bone_set = s.bone_set;
                s.model.put(row.model);
                break;
            }
        out[i] = row;
    }
    return KILN_OK;
}

bool preview_worn(uint32_t list) {
    const std::shared_ptr<const Plan> plan = list ? g_table.plan() : nullptr;
    return plan && plan->find(list);
}

uint64_t preview_sequence(uint32_t list) {
    const auto plan = g_table.plan();
    const auto* row = plan ? plan->find(list) : nullptr;
    return row ? row->sequence : UINT64_MAX;
}

bool preview_model(const void* items, uint32_t item, uint32_t blend, uint8_t model[16]) {
    if (!g_ready.load(std::memory_order_acquire) || !items) return false;
    char faulted[160] = "";
    bool there = false;
    {
        std::lock_guard lock(g_stage_mu);
        if (g_preview.failed) return false;
        Live game;
        game.items = items;
        Guid g;
        there = game.select_model(item, blend, &g) && !g.zero();
        if (there) g.put(model);
        if (game.faulted) {
            g_preview.failed = true;
            say_fault(faulted, game);
        }
    }
    if (*faulted) kpp::parts_fault(faulted);
    return there;
}

std::shared_ptr<const PreviewItems> preview_items(const void* registry, uint32_t list, uint32_t blend) {
    const auto plan = list ? g_table.plan() : nullptr;
    const PlanEntity* row = plan ? plan->find(list) : nullptr;
    if (!row) return {};
    blend |= row->fits;
    std::shared_ptr<PreviewItems> items;
    for (const PlanPart& part : row->parts) {
        if (!part.def) continue;
        const Variant* model = choose(part.def->models, blend);
        if (!model || !model->model.zero()) continue;
        uint8_t bytes[16];
        if (!preview_model(registry, part.def->item, blend, bytes)) continue;
        if (!items) items = std::make_shared<PreviewItems>();
        items->models.emplace(std::make_pair(part.def->item, blend), Guid::of(bytes));
    }
    return items;
}

bool preview_step(const PreviewFigure& f, kpp::Loads& loads, PreviewMasks* out) {
    *out = {};
    if (!g_ready.load(std::memory_order_acquire) || !f.scene) return false;
    char faulted[160] = "";
    {
        std::lock_guard lock(g_stage_mu);
        Preview& p = g_preview;
        if (p.failed) return false;
        Live game;
        game.in_world = false;
        game.scene = f.scene;
        game.renderer = reinterpret_cast<void*>(pointer(reinterpret_cast<uintptr_t>(f.scene) + g_cst.renderer));
        if (!game.renderer) return false;
        game.models = reinterpret_cast<void*>(pointer(reinterpret_cast<uintptr_t>(game.renderer) + g_cst.models));
        game.resolved = f.items.get();
        if (!game.models) return false;
        if (p.renderer != game.renderer || p.models != game.models) {  // a new scene or device
            p.runner.world_gone([&](const void* model) {
                if (p.models == game.models) game.release(model);
            });
            if (p.models && p.models != game.models) loads.forget();
            p.renderer = game.renderer;
            p.models = game.models;
            p.pose = 0;
            p.raised = false;
        }
        loads.step(game, [](const Guid& model) {
            uint8_t bytes[16];
            model.put(bytes);
            char text[33];
            for (int i = 0; i < 16; ++i) std::snprintf(text + i * 2, 3, "%02x", bytes[i]);
            logf(KILN_LOG_WARN, "visuals: the character preview keeps the game's part: the model %s is not in this game or did "
                                "not load. Kiln keeps trying", text);
        });
        if (g_preview_defs_changed.exchange(false)) {
            p.runner.try_again();
            p.version = 0;
        }
        if (const uint64_t version = g_table.version(); p.version != version || p.list != f.list || p.sequence != f.sequence) {
            const std::shared_ptr<const Plan> all = f.list ? g_table.plan() : nullptr;
            const PlanEntity* mine = all ? all->find(f.list) : nullptr;
            p.plan.list.clear();
            // The editor publishes the next slot's list before naming its figure. A pending
            // Update of the old slot must never borrow the replacement, even for one frame.
            if (mine && (!f.sequence || mine->sequence == f.sequence)) {
                p.plan.list.push_back(*mine);
                p.plan.list.back().entity = kPreviewCharacter;
            }
            p.version = version;
            p.list = f.list;
            p.sequence = f.sequence;
        }
        const PlanEntity* planned = p.plan.find(kPreviewCharacter);
        if (!game.faulted) p.runner.begin(++p.steps, planned ? &p.plan : nullptr, game);
        std::vector<Guid> regions;
        if (planned && !game.faulted) {
            Character c;
            c.entity = kPreviewCharacter;
            c.transform = f.transform;
            c.pose = p.pose == f.pose ? f.pose : 0;  // a new pose has no figure in it in its first update
            c.hide = f.hide;
            c.raw_hide = f.worn_hide;
            c.blend = f.blend | planned->fits;
            std::memcpy(c.handles, f.handles, sizeof c.handles);
            std::memcpy(c.colors, f.colors, sizeof c.colors);
            c.hair_gradient = f.hair_gradient;
            c.beard_gradient = f.beard_gradient;
            const std::vector<Seen>& rows = p.runner.step(*planned, c, game);
            regions = planned->regions;
            for (size_t i = 0; i < rows.size() && i < planned->parts.size(); ++i)
                if (const Def* def = planned->parts[i].def.get(); def && rows[i].state == kDrawn)
                    regions.insert(regions.end(), def->regions.begin(), def->regions.end());
            out->hides = p.runner.hides(kPreviewCharacter);
            out->fits = planned->fits;
        }
        p.pose = f.pose;
        if (kbr::regions_active() && (p.raised || !regions.empty())) {
            p.raised = false;
            for (uint32_t s = 0; s < kSlots && !game.faulted; ++s)
                if (f.handles[s])
                    p.raised |= kbr::regions_apply(game.renderer, f.handles[s], f.models[s], regions, &game.faulted, &game.fault);
        }
        if (game.faulted) {
            p.failed = true;
            say_fault(faulted, game);
        }
    }
    if (*faulted) kpp::parts_fault(faulted);
    return !*faulted;
}

bool preview_drop(const void* scene, kpp::Loads& loads, bool replacing) {
    char faulted[160] = "";
    {
        std::lock_guard lock(g_stage_mu);
        Preview& p = g_preview;
        Live game;
        game.in_world = false;
        game.scene = scene;
        game.renderer = scene ? reinterpret_cast<void*>(pointer(reinterpret_cast<uintptr_t>(scene) + g_cst.renderer)) : nullptr;
        game.models = game.renderer ? reinterpret_cast<void*>(pointer(reinterpret_cast<uintptr_t>(game.renderer) + g_cst.models)) : nullptr;
        // A temporary loss of the scene is not proof the manager is gone. Retain both sets of
        // references until another Update supplies a live renderer, as on a world change.
        if (p.models && !game.models) return false;
        if (game.renderer && game.renderer == p.renderer && p.models == game.models) p.runner.drop_all(game);
        else p.runner.world_gone([&](const void* model) {
            if (p.models == game.models) game.release(model);
        });
        if (game.models && (!p.models || game.models == p.models)) loads.drop(game, replacing);
        else loads.forget();
        p.plan.list.clear();
        p.version = 0;
        p.list = p.pose = 0;
        p.renderer = nullptr;
        p.models = loads.any() ? game.models : nullptr;
        p.raised = false;
        if (game.faulted) {
            p.failed = true;
            say_fault(faulted, game);
        }
    }
    if (*faulted) kpp::parts_fault(faulted);
    return true;
}

bool preview_has() {
    std::lock_guard lock(g_stage_mu);
    return g_preview.runner.instances() != 0;
}

uint32_t preview_gradient(const void* registry, uint32_t color) { return gradient_of(registry, color); }

}  // namespace kpl
