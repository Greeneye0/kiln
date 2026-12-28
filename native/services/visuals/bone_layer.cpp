// SPDX-License-Identifier: MIT
// gate: binder visuals (the player character's bones on this PC: the pose tap combat.graphEval.poseReady, two client program
// stages, and the pose's own matrices, all client drawing only)
// gate: raw-function hooks anim/PoseMatrices via kiln.hooks raw_detour (no gameFunctions id) and calls the game's graph handle
// lookup anim/GraphInstance
// kiln.visuals bone layer (native/core/abi/services/kiln_bone_layer.h; docs/re/bone-layer.md):
//  - A stage after client_update_animation_graph_2 turns each character's rows (clips, turns by code, sizes) into one
//    layer for this step and publishes it under the character's graph instance.
//  - The tap poseReady (inside the graph evaluator, before the attachment slots are built from the pose) lays the layer
//    over the finished pose, once a frame.
//  - Thickness: a stage after update_animation_graph_pose_2 publishes each sized character's poses by where their local
//    joints are, and a link after anim/PoseMatrices scales the axes of the matrices made from them. The same stage keeps
//    what was drawn of a character somebody asks about.
// The tap, the link and both stages are only in while somebody has a row. The tap and the link run on the game's workers
// for every animated thing: they read one published table (bone_layer_core.h) and nothing else.
#include <algorithm>
#include <atomic>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "bone_layer.h"
#include "bone_layer_core.h"
#include "bone_run.h"
#include "game_functions/combat.g.h"
#include "kiln_game_enum.hpp"
#include "kiln_hook.hpp"
#include "../owner_retire.h"
#include "own_pose.h"
#include "preview_shape.h"
#include "seh.h"
#include "services/kiln_hooks.h"
#include "services/kiln_types.h"

namespace kbl {
namespace {

namespace gf = kiln::gate::functions;
using PoseTap = gf::combat::graphEval::tap_poseReady;

constexpr char kLayerRow[] = "visuals.bone_layer";
constexpr char kSizeRow[] = "visuals.body_proportions";
// kiln-game-value: not a game value: how long drawn() keeps a character watched (ms), how many steps a character whose rows
// are gone waits for its stage, how often the wraps are looked at, and how many client steps lengths wait before warning
constexpr int64_t kWatchMs = 2000;
constexpr uint32_t kReleaseSteps = 120, kCheckEvery = 30, kLengthsWarnSteps = 60;
// kiln-game-value: not a game value: how long the hips take from the legs' height to a seat's and back (ms)
constexpr float kHipsMs = 250;
// kiln-game-value: not a game value: the largest actor component read (its size is the build's own, from kiln.types)
constexpr uint32_t kActorBytes = 8192;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnCapsApi* g_caps = nullptr;
const KilnWorldApi* g_world = nullptr;

// ---- what the workers read (heap for the process: never destroyed under a game thread) ----
Published<Layer>& g_layers = *new Published<Layer>();           // by graph instance
Published<Thickness>& g_thickness = *new Published<Thickness>();  // by the pose's local joints
Published<char>& g_wanted = *new Published<char>();             // by entity id: what the stages work on
Layout g_layout;        // written once before the tap or the link can be in
StoreLayout g_store_layout;
uint32_t g_render_scene_poses = 0;  // the pose store inside a RenderScene
std::atomic<bool> g_tap_on{false}, g_link_on{false}, g_fault{false};
std::atomic<uint64_t> g_poses{0}, g_matrices{0};
std::atomic<bool> g_drew_lengths{false}, g_warned_lengths{false};
std::atomic<uint8_t> g_reject_state{0}, g_wrong_pass_state{0};  // 0 none, 1 writing, 2 ready
std::atomic<uint64_t> g_rej_depth{0}, g_rej_stride{0}, g_rej_frame{0};
std::atomic<uint32_t> g_rej_hjoints{0}, g_rej_flags{0};
std::atomic<uint8_t> g_wrong_pass{0}, g_want_pass{0};

using InstanceFn = uint8_t* (*)(void* system, uint32_t handle);
InstanceFn g_instance_of = nullptr;
uintptr_t g_matrices_fn = 0;
void* g_matrices_orig = nullptr;  // written by the first link, before the link is in the chain

// ---- layouts from kiln.types (Pre, written once before g_types_ok) ----
struct Reflected {
    uint32_t graph_handle = 0, pose_handle = 0;            // in AnimationGraphComponent2
    uint32_t position = 0, orientation = 0, scale = 0;     // in RenderTransform
    // Where the state of an actor is, in the component the client goes by and in what the server sent; hash 0: not on
    // this build. None: the hips always follow the legs
    struct Actor {
        uint32_t hash = 0, size = 0, state = 0, set = 0, unset = 0, plays = 0;
    } actors[2];
    uint8_t playing = 0;  // in `plays`: a sequence runs
    uint64_t rests = 0;   // the states in which the game has put the hips on something
    uint32_t attachment = 0, attachment_size = 0, attached_to = 0;  // EntityAttachment: whoever rides or is carried
} g_types;
std::atomic<bool> g_types_ok{false};

// ---- the rows and what the stages made of them (g_mu) ----
struct Character {
    KilnOwner playing_owner = 0, turns_owner = 0, sizes_owner = 0;
    std::vector<KilnBoneClipRow> playing;
    std::vector<KilnBoneTurnRow> turns;
    bool sized = false;
    Sizes sizes;
    float hips = 1;  // how far the hips follow the legs now
    int64_t hips_at = 0;  // when that was last looked at, 0: never
    int64_t watched_until = 0;
    bool silhouette = false;
    bool watched() const { return silhouette || watched_until != 0; }
    uint64_t version = 0;  // of its rows
    bool layered() const { return !playing.empty() || !turns.empty() || sized; }
};
struct Live {
    uintptr_t instance = 0;
    std::shared_ptr<const Layer> layer;
    uint64_t step = 0, built = 0;  // seen in, made in
    uint64_t version = 0;          // of the rows it was made of
};
struct Mesh {
    uintptr_t locals = 0;
    std::shared_ptr<const Thickness> thickness;
    std::shared_ptr<const void> set_file;  // whose parents it was made with; null: the player's own pose
    bool operator==(const Mesh&) const = default;
};
struct Meshes {
    std::vector<Mesh> poses;
    uint64_t step = 0;
};
struct Seen {
    Placed at;
    bool placed = false;
    std::vector<float> matrices, locals;
    int64_t when = 0;
};

std::mutex g_mu;
std::shared_ptr<const Clips>& g_clips = *new std::shared_ptr<const Clips>(std::make_shared<const Clips>());
KilnOwner g_clips_owner = 0;
uint64_t g_versions = 0;
std::unordered_map<uint32_t, Character>& g_characters = *new std::unordered_map<uint32_t, Character>();
std::unordered_map<uint32_t, Live>& g_live = *new std::unordered_map<uint32_t, Live>();
std::unordered_map<uint32_t, Meshes>& g_meshes = *new std::unordered_map<uint32_t, Meshes>();
std::unordered_map<uint32_t, Seen>& g_seen = *new std::unordered_map<uint32_t, Seen>();
std::unordered_map<uint32_t, uint32_t>& g_release = *new std::unordered_map<uint32_t, uint32_t>();  // entity -> steps left

std::atomic<bool> g_busy{false};  // somebody has a row or asked for a bone, or something of ours is in the game still
std::atomic<uint64_t> g_crowded{0};  // the last step a character was left over in, plus one
std::atomic<uint32_t> g_waited{0};

enum Phase : int { kOff = 0, kOn = 1, kFailed = 2 };
std::atomic<int> g_layer_phase{kOff}, g_size_phase{kOff};

// ---- the two programs ----
struct Stage {
    const char* program;
    const char* system_name;  // its system write slot
    KilnHandle handle = 0;
    std::atomic<int32_t> component{-1}, system{-1}, transform{-1};
    uint32_t tries = 0;
};
Stage g_graph{"client_update_animation_graph_2", "AnimationGraphSystem"};
Stage g_pose{"update_animation_graph_pose_2", "RenderScene"};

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

void report(const char* row, uint32_t state, uint32_t reason, const std::string& text) {
    if (g_caps && g_caps->report) g_caps->report(g_owner, ks(row), state, reason, KilnStr{text.data(), text.size()});
}

void fail(std::atomic<int>& phase, const char* row, const std::string& why) {
    if (phase.exchange(kFailed) == kFailed) return;
    logf(KILN_LOG_WARN, "visuals: %s is off here: %s", row, why.c_str());
    report(row, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, why);
}
void fail_all(const std::string& why) {
    fail(g_layer_phase, kLayerRow, why);
    fail(g_size_phase, kSizeRow, why);
}

using kbr::guarded;
using kbr::run_guarded;

// A worker met a fault: nothing is drawn any more, and the client's Pre takes the tap and the link out and says so.
void faulted() noexcept {
    g_fault.store(true, std::memory_order_release);
    g_tap_on.store(false, std::memory_order_release);
    g_link_on.store(false, std::memory_order_release);
}

// ---- the tap and the link (game workers) ----
void on_pose_ready(const PoseTap::Event& ev) {
    if (!g_tap_on.load(std::memory_order_acquire)) return;
    PoseNote note;
    const Posed r = on_pose(static_cast<uint8_t*>(ev.instance), static_cast<const uint8_t*>(ev.poseStack), ev.pass, g_layers,
                            g_layout, &run_guarded, &note);
    if (r == Posed::Applied) {
        g_poses.fetch_add(1, std::memory_order_relaxed);
        if (note.drew_lengths && !g_drew_lengths.load(std::memory_order_relaxed))
            g_drew_lengths.store(true, std::memory_order_release);
    } else if (r == Posed::Faulted) {
        faulted();
    } else if (note.has_lengths) {
        if (r == Posed::NotThisPose && g_reject_state.load(std::memory_order_relaxed) == 0) {
            uint8_t want = 0;
            if (g_reject_state.compare_exchange_strong(want, 1, std::memory_order_acq_rel, std::memory_order_relaxed)) {
                g_rej_depth.store(note.reject.depth, std::memory_order_relaxed);
                g_rej_stride.store(note.reject.stride, std::memory_order_relaxed);
                g_rej_frame.store(note.reject.frame, std::memory_order_relaxed);
                g_rej_hjoints.store(note.reject.hierarchy_joints, std::memory_order_relaxed);
                const uint32_t flags = (note.reject.has_stack ? 1u : 0u) | (note.reject.has_hierarchy ? 2u : 0u) |
                                       (note.reject.has_buffer ? 4u : 0u) | (note.reject.has_parents ? 8u : 0u);
                g_rej_flags.store(flags, std::memory_order_relaxed);
                g_reject_state.store(2, std::memory_order_release);
            }
        } else if (r == Posed::NotThisPass && g_wrong_pass_state.load(std::memory_order_relaxed) == 0) {
            uint8_t want = 0;
            if (g_wrong_pass_state.compare_exchange_strong(want, 1, std::memory_order_acq_rel, std::memory_order_relaxed)) {
                g_wrong_pass.store(ev.pass, std::memory_order_relaxed);
                g_want_pass.store(note.two_pass ? 1u : 0u, std::memory_order_relaxed);
                g_wrong_pass_state.store(2, std::memory_order_release);
            }
        }
    }
}

void hk_pose_matrices(void* out_span, void* in_span, const void* hierarchy) {
    void (*orig)(void*, void*, const void*) = nullptr;
    std::memcpy(&orig, &g_matrices_orig, sizeof orig);
    orig(out_span, in_span, hierarchy);
    if (!g_link_on.load(std::memory_order_acquire)) return;
    const Posed r = on_matrices(static_cast<void* const*>(out_span), static_cast<void* const*>(in_span),
                                static_cast<const uint8_t*>(hierarchy), g_thickness, g_layout, &run_guarded);
    if (r == Posed::Applied) g_matrices.fetch_add(1, std::memory_order_relaxed);
    else if (r == Posed::Faulted) faulted();
}

// ---- publishing (g_mu held) ----
void publish_wanted_locked() {
    static const std::shared_ptr<const char> mark = std::make_shared<const char>('x');
    std::vector<Published<char>::Row> rows;
    for (const auto& [entity, c] : g_characters)
        if (c.layered() || c.watched()) rows.push_back({entity, mark});
    for (const auto& [entity, left] : g_release) rows.push_back({entity, mark});
    g_wanted.publish(rows);
}

void publish_layers_locked() {
    std::vector<Published<Layer>::Row> rows;
    for (const auto& [entity, live] : g_live) rows.push_back({live.instance, live.layer});
    g_layers.publish(rows);
}

void publish_meshes_locked() {
    std::vector<Published<Thickness>::Row> rows;
    for (const auto& [entity, meshes] : g_meshes)
        for (const Mesh& m : meshes.poses) rows.push_back({m.locals, m.thickness});
    g_thickness.publish(rows);
}

// What no stage has come to for two steps goes: its instance or pose may be another's by now.
void expire_locked(uint64_t step) {
    const bool layers = std::erase_if(g_live, [&](const auto& kv) { return kv.second.step + 1 < step; }) != 0;
    const bool meshes = std::erase_if(g_meshes, [&](const auto& kv) { return kv.second.step + 1 < step; }) != 0;
    if (layers) publish_layers_locked();
    if (meshes) publish_meshes_locked();
}

// The character's rows changed. One without a layer any more is evaluated once more, so the game's own pose comes back.
void changed_locked(uint32_t entity) {
    const auto found = g_characters.find(entity);
    if (found == g_characters.end()) return;
    Character& c = found->second;
    c.version = ++g_versions;
    if (!c.layered()) {
        const bool was = g_live.erase(entity) != 0;
        if (g_meshes.erase(entity)) publish_meshes_locked();
        if (was) {
            g_release[entity] = kReleaseSteps;
            publish_layers_locked();
        }
        if (!c.watched()) g_characters.erase(found);
    }
    publish_wanted_locked();
}

Character& character_locked(uint32_t entity) {
    g_busy.store(true, std::memory_order_release);
    return g_characters[entity];
}

// ---- the stages (client world slices: its thread or workers; two can run at once) ----
struct Walk {
    KilnGameSlice* slice;
    const Stage* stage;
    int64_t now;
    bool changed = false;
    void* system = nullptr;
    // While the time of a step isn't enough for every layer, the ones that waited longest are made first, in a walk of
    // their own; `done`: whom that walk took.
    bool longest_only = false;
    uint64_t oldest = 0;
    std::vector<uint32_t> done{};
    uint32_t left = 0;  // characters there was no time for
    kbr::Clock::time_point began = kbr::Clock::now();
    bool any = false;   // one was made: the first always is, however long it takes, or it would never get its turn
    bool late() const { return any && kbr::Clock::now() - began > kbr::kSliceTime; }
};

void* slot(Walk& w, uint64_t* iter, int32_t list, int32_t index, uint32_t need) {
    uint32_t size = 0;
    uint8_t writable = 0;
    void* p = g_world->game_slice_slot(w.slice, iter, list, index, &size, &writable);
    return p && size >= need ? p : nullptr;
}

uint32_t component_u32(Walk& w, uint64_t* iter, uint32_t offset) {
    const auto* component = static_cast<const uint8_t*>(
        slot(w, iter, KILN_GAME_LIST_WRITE, w.stage->component.load(std::memory_order_relaxed), offset + 4));
    uint32_t v = 0;
    if (component) std::memcpy(&v, component + offset, sizeof v);
    return v;
}

// 1: the hips follow the legs' length. 0: the game has put them on something, and there they stay: a seat, a bed, a wall, a
// rope, a glider (the actor's state), or a mount or whatever else carries the character (EntityAttachment, which no state
// tells of). -1: it can't be told now.
int hips_follow(uint32_t entity) {
    const uint64_t session = g_world->game_world_session(KILN_WORLD_CLIENT);
    KilnObjectRef ref{};
    ref.size = sizeof ref;
    if (!session || g_world->entity_open(g_owner, g_owner, KILN_WORLD_CLIENT, session, entity, &ref) != KILN_OK) return -1;
    uint8_t bytes[kActorBytes];
    const auto component = [&](uint32_t hash, uint32_t size) {
        uint32_t n = 0;
        const KilnResult rc = g_world->ecs_snapshot(g_owner, &ref, hash, bytes, sizeof bytes, &n);
        return rc == KILN_OK && n != size ? static_cast<KilnResult>(KILN_ECS_ERR_UNREADABLE) : rc;
    };
    if (g_types.attachment) {
        const KilnResult rc = component(g_types.attachment, g_types.attachment_size);
        if (rc != KILN_OK && rc != KILN_ERR_NOT_FOUND) return -1;
        // an entity id, 0 and all ones: none
        if (rc == KILN_OK && read<uint32_t>(bytes + g_types.attached_to) + 1u > 1u) return 0;
    }
    bool known = false;
    for (const Reflected::Actor& a : g_types.actors) {
        if (!a.hash) continue;
        known = true;
        const KilnResult rc = component(a.hash, a.size);
        if (rc == KILN_ERR_NOT_FOUND) continue;
        if (rc != KILN_OK) return -1;
        const ActorState now{read<uint64_t>(bytes + a.state), read<uint64_t>(bytes + a.set), read<uint64_t>(bytes + a.unset),
                             (bytes[a.plays] & g_types.playing) != 0};
        return effective(now) & g_types.rests ? 0 : 1;
    }
    return known ? -1 : 1;
}

bool placed_of(Walk& w, uint64_t* iter, Placed* out) {
    uint32_t need = g_types.position + 24;
    if (need < g_types.orientation + 16) need = g_types.orientation + 16;
    if (need < g_types.scale + 12) need = g_types.scale + 12;
    const auto* t = static_cast<const uint8_t*>(
        slot(w, iter, KILN_GAME_LIST_READ, w.stage->transform.load(std::memory_order_relaxed), need));
    if (!t) return false;
    int64_t fixed[3];
    float turn[4], scale[3];
    std::memcpy(fixed, t + g_types.position, sizeof fixed);
    std::memcpy(turn, t + g_types.orientation, sizeof turn);
    std::memcpy(scale, t + g_types.scale, sizeof scale);
    // kiln-game-value: record keen::WorldPosition: metres in 32.32 fixed point
    for (int i = 0; i < 3; ++i) out->position[i] = static_cast<double>(fixed[i]) / 4294967296.0;
    out->turn = kbc::normalized({turn[0], turn[1], turn[2], turn[3]});
    out->scale = {scale[0], scale[1], scale[2]};
    return true;
}

// How far the hips follow the legs at `now`: on the way to where the game has them, never in one jump.
float hips_of(Character& c, int follow, int64_t now) {
    if (follow >= 0) {
        const float want = follow ? 1.f : 0.f, way = static_cast<float>(now - c.hips_at) / kHipsMs;
        c.hips = !c.hips_at ? want : c.hips < want ? std::min(want, c.hips + way) : std::max(want, c.hips - way);
    }
    c.hips_at = now;
    return c.hips;
}

// After client_update_animation_graph_2: this step's layer of every character in the slice.
uint32_t KILN_CALL graph_one(uint64_t* iter, uint32_t, KilnEntity entity, void* user) {
    Walk& w = *static_cast<Walk*>(user);
    if (!g_wanted.find(entity)) return 0;
    Character rows;  // as they are now
    std::shared_ptr<const Clips> clips;
    Live had;
    bool released = false;
    {
        std::lock_guard lock(g_mu);
        if (const auto live = g_live.find(entity); live != g_live.end()) had = live->second;
        if (const auto c = g_characters.find(entity); c != g_characters.end()) {
            if (w.longest_only && (!c->second.layered() || had.built != w.oldest)) return 0;
            rows = c->second;
        } else if (w.longest_only) {
            return 0;
        }
        clips = g_clips;
        released = g_release.count(entity) != 0;
    }
    if (w.longest_only) w.done.push_back(entity);
    else if (std::find(w.done.begin(), w.done.end(), entity) != w.done.end()) return 0;
    Placed at;
    const bool placed = rows.watched() && placed_of(w, iter, &at);
    uint8_t* instance = nullptr;
    if (rows.layered() || released) {
        if (!w.system)
            w.system = g_world->game_slice_slot(w.slice, iter, KILN_GAME_LIST_SYS_WRITE,
                                                w.stage->system.load(std::memory_order_relaxed), nullptr, nullptr);
        const uint32_t handle = component_u32(w, iter, g_types.graph_handle);
        if (w.system && handle && !guarded([&] { instance = g_instance_of(w.system, handle); })) {
            instance = nullptr;
            faulted();
        }
    }
    std::shared_ptr<const Layer> layer;
    uint64_t built = w.slice->step, version = rows.version;
    if (instance && rows.layered()) {
        const bool same = had.layer && had.instance == reinterpret_cast<uintptr_t>(instance);
        if (rows.sized && rows.sizes.moves_feet()) (void)hips_of(rows, hips_follow(entity), w.now);
        if (same && had.version == rows.version && rows.playing.empty() && (!had.layer->sized || had.layer->hips_follow == rows.hips)) {
            layer = had.layer;  // nothing about it moves
        } else if (w.late()) {
            // no time left in this step: it keeps the bones it had, and is among the first of the next
            ++w.left;
            built = had.built, version = had.version;
            if (same) layer = had.layer;
        } else {
            auto made = std::make_shared<Layer>();
            build_layer(*clips, rows.playing, rows.turns, w.now, *made);
            w.any = true;
            if (rows.sized) made->sized = true, made->sizes = rows.sizes, made->hips_follow = rows.hips;
            layer = std::move(made);
        }
    }

    std::lock_guard lock(g_mu);
    if (placed) {
        Seen& seen = g_seen[entity];
        seen.at = at, seen.placed = true;
    }
    // the evaluator skips a pose nothing has changed for: a layer changes it, and so does taking one away
    if (instance && !guarded([&] { instance[g_layout.force] = 1; })) faulted();
    if (released && instance) {
        g_release.erase(entity);
        publish_wanted_locked();
    }
    const auto c = g_characters.find(entity);
    if (c != g_characters.end()) c->second.hips = rows.hips, c->second.hips_at = rows.hips_at;
    if (layer && !layer->empty() && c != g_characters.end() && c->second.layered()) {
        Live& live = g_live[entity];
        w.changed |= live.layer != layer || live.instance != reinterpret_cast<uintptr_t>(instance);
        live = {reinterpret_cast<uintptr_t>(instance), std::move(layer), w.slice->step, built, version};
    } else if (g_live.erase(entity)) {
        w.changed = true;
    }
    return 0;
}

// After update_animation_graph_pose_2: the poses thickness goes to, and what was drawn of a watched character.
uint32_t KILN_CALL pose_one(uint64_t* iter, uint32_t, KilnEntity entity, void* user) {
    Walk& w = *static_cast<Walk*>(user);
    if (!g_wanted.find(entity)) return 0;
    Sizes sizes;
    bool thick = false, watched = false;
    std::vector<Mesh> had;
    uint64_t version = 0;
    {
        std::lock_guard lock(g_mu);
        const auto c = g_characters.find(entity);
        if (c == g_characters.end()) return 0;
        thick = c->second.sized && c->second.sizes.any_thickness() && g_size_phase.load() == kOn;
        if (thick) sizes = c->second.sizes;
        watched = c->second.watched();
        version = c->second.version;
        if (const auto m = g_meshes.find(entity); m != g_meshes.end()) had = m->second.poses;
    }
    if (!thick && !watched) return 0;
    if (!w.system)
        w.system = g_world->game_slice_slot(w.slice, iter, KILN_GAME_LIST_SYS_WRITE,
                                            w.stage->system.load(std::memory_order_relaxed), nullptr, nullptr);
    if (!w.system) return 0;
    const uint8_t* store = nullptr;
    PoseRecord record;
    bool found = false;
    const uint32_t handle = component_u32(w, iter, g_types.pose_handle);
    std::vector<float> matrices, locals;
    if (watched) matrices.resize(size_t{kJoints} * kMatrixFloats), locals.resize(size_t{kJoints} * kLocalBytes / sizeof(float));
    if (!guarded([&] {
            store = read<const uint8_t*>(static_cast<const uint8_t*>(w.system) + g_render_scene_poses);
            found = find_pose(store, handle, g_store_layout, &record) && record.joints == kJoints;
            if (found && watched && record.matrices) {
                std::memcpy(matrices.data(), record.matrices, matrices.size() * sizeof(float));
                std::memcpy(locals.data(), record.locals, locals.size() * sizeof(float));
            }
        })) {
        faulted();
        return 0;
    }
    Meshes meshes;
    meshes.step = w.slice->step;
    if (thick && found) {
        // one made in an earlier step serves as long as the pose, its joints and the sizes are the same
        const auto add = [&](const PoseRecord& pose, const uint16_t* parents, std::shared_ptr<const void> set_file) {
            const auto locals_at = reinterpret_cast<uintptr_t>(pose.locals);
            for (const Mesh& m : had)
                if (m.locals == locals_at && m.set_file == set_file && m.thickness->joints == pose.joints) {
                    meshes.poses.push_back(m);
                    return;
                }
            auto t = std::make_shared<Thickness>();
            if (thickness_of(sizes, pose.joints, parents, *t)) meshes.poses.push_back({locals_at, std::move(t), std::move(set_file)});
        };
        add(record, nullptr, nullptr);
        // the poses of the character's own bone sets: their first joints are the player's
        std::vector<kop::OwnPoseRef> refs(4);
        uint32_t count = 0;
        for (;;) {
            if (!kop::own_poses(entity, refs.data(), static_cast<uint32_t>(refs.size()), &count)) count = 0;
            if (count <= refs.size()) break;
            refs.resize(count);
        }
        for (uint32_t i = 0; i < count; ++i) {
            PoseRecord set;
            bool ok = false;
            if (!guarded([&] { ok = find_pose(store, refs[i].pose, g_store_layout, &set) && set.joints == kJoints + refs[i].own_joints; })) {
                faulted();
                return 0;
            }
            if (ok) add(set, refs[i].parents, refs[i].set_file);
        }
    }

    std::lock_guard lock(g_mu);
    if (watched && found && record.matrices) {
        Seen& seen = g_seen[entity];
        seen.matrices = std::move(matrices), seen.locals = std::move(locals), seen.when = w.now;
    }
    const auto c = g_characters.find(entity);
    if (!meshes.poses.empty() && c != g_characters.end() && c->second.sized && c->second.version == version) {
        Meshes& now = g_meshes[entity];
        w.changed |= now.poses != meshes.poses;
        now = std::move(meshes);
    } else if (g_meshes.erase(entity)) {
        w.changed = true;
    }
    return 0;
}

bool walkable(const KilnGameSlice* slice) {
    return slice && slice->world_kind == KILN_WORLD_CLIENT && slice->count && slice->entity_ids && g_wanted.live() &&
           g_types_ok.load(std::memory_order_acquire) && !g_fault.load(std::memory_order_acquire);
}

// The step in which the longest waiting layer of the slice's characters was made.
uint64_t longest_waiting(const KilnGameSlice* slice) {
    uint64_t oldest = ~uint64_t{0};
    const auto* id = reinterpret_cast<const uint8_t*>(slice->entity_ids);
    std::lock_guard lock(g_mu);
    for (uint32_t i = 0; i < slice->count; ++i, id += slice->entity_stride) {
        const auto c = g_characters.find(read<uint32_t>(id));
        if (c == g_characters.end() || !c->second.layered()) continue;
        const auto live = g_live.find(c->first);
        oldest = std::min(oldest, live == g_live.end() ? 0 : live->second.built);
    }
    return oldest;
}

// Characters whose bones wait for the next step: said once, with the clips that take the time.
void say_who_waits(uint64_t step, uint32_t left) {
    g_crowded.store(step + 1, std::memory_order_relaxed);
    const uint32_t waited = g_waited.fetch_add(left, std::memory_order_relaxed);
    if (waited >= kbr::kSayWaiting || waited + left < kbr::kSayWaiting) return;
    std::string names;
    {
        std::lock_guard lock(g_mu);
        std::unordered_set<uint32_t> named;
        for (const auto& [entity, c] : g_characters)
            for (const KilnBoneClipRow& r : c.playing)
                if (const auto clip = g_clips->find(r.clip); clip != g_clips->end() && named.insert(r.clip).second)
                    names += (names.empty() ? "" : ", ") + clip->second->name;
    }
    logf(KILN_LOG_WARN, "visuals: more characters play bone clips or have bones turned by code here than a step has time for "
                        "(%d us): their bones move less often. Clips: %.200s",
         static_cast<int>(kbr::kSliceTime.count()), names.empty() ? "none" : names.c_str());
}

void KILN_CALL stage_graph(KilnGameSlice* slice, void* user) {
    if (!walkable(slice)) return;
    Walk w{slice, static_cast<const Stage*>(user), kbr::clock_ms()};
    if (const uint64_t last = g_crowded.load(std::memory_order_relaxed); last == slice->step || last == slice->step + 1) {
        w.oldest = longest_waiting(slice);
        w.longest_only = true;
        g_world->game_slice_iterate(slice, &graph_one, &w);
        w.longest_only = false;
    }
    g_world->game_slice_iterate(slice, &graph_one, &w);
    if (w.left) say_who_waits(slice->step, w.left);
    if (!w.changed) return;
    std::lock_guard lock(g_mu);
    expire_locked(slice->step);
    publish_layers_locked();
}

void KILN_CALL stage_pose(KilnGameSlice* slice, void* user) {
    if (!walkable(slice)) return;
    Walk w{slice, static_cast<const Stage*>(user), kbr::clock_ms()};
    g_world->game_slice_iterate(slice, &pose_one, &w);
    if (!w.changed) return;
    std::lock_guard lock(g_mu);
    publish_meshes_locked();
}

// ---- in and out (the client's Pre; unload) ----
std::mutex g_arm_mu;  // the four below
gf::Subscription& g_tap = *new gf::Subscription();
const KilnHooksApi* g_hooks = nullptr;
KilnHandle g_link = 0;
KilnHandle g_pre_sub = 0;
uint64_t g_session = 0, g_pre = 0;
uint32_t g_lengths_wait = 0;
bool g_types_tried = false, g_said_tap = false, g_said_link = false, g_said_lengths = false;

void tap_disabled(KilnHandle) {
    faulted();
}

void arm_tap(bool want) {
    if (want == static_cast<bool>(g_tap)) return;
    if (!want) {
        g_tap_on.store(false, std::memory_order_release);
        g_tap.reset();
        return;
    }
    g_tap = PoseTap::observe<&on_pose_ready>(g_owner, 0, 0, "visuals/PoseReady", &tap_disabled);
    if (!g_tap) {
        fail_all("the pose tap could not be linked (rc=" + std::to_string(g_tap.status()) + ")");
        return;
    }
    g_tap_on.store(true, std::memory_order_release);
    if (!g_said_tap) {
        g_said_tap = true;
        logf(KILN_LOG_INFO, "visuals: bone layer in (a character's bones are moved here)");
    }
}

void arm_link(bool want) {
    if (want == (g_link != 0)) return;
    if (!want) {
        g_link_on.store(false, std::memory_order_release);
        if (g_hooks && g_hooks->revoke) g_hooks->revoke(g_link);
        g_link = 0;
        return;
    }
    KilnHookOrder order{};
    order.size = sizeof order;
    order.label = ks("visuals/PoseMatrices");
    void* again = nullptr;
    void** orig = g_matrices_orig ? &again : &g_matrices_orig;
    const KilnResult rc = g_hooks->raw_detour(g_owner, g_matrices_fn, &order, reinterpret_cast<void*>(&hk_pose_matrices), orig, &g_link);
    if (rc != KILN_OK) {
        g_link = 0;
        fail(g_size_phase, kSizeRow, "the pose's matrices could not be linked (rc=" + std::to_string(static_cast<int>(rc)) + ")");
        return;
    }
    g_link_on.store(true, std::memory_order_release);
    if (!g_said_link) {
        g_said_link = true;
        logf(KILN_LOG_INFO, "visuals: body proportions draw thickness here");
    }
}

int32_t slot_of(int32_t program, int32_t list, const char* name) {
    KilnStr names[32]{};
    const int32_t n = g_world->game_program_list(KILN_WORLD_CLIENT, program, list, names, 32);
    for (int32_t i = 0; i < n && i < 32; ++i)
        if (std::string_view(names[i].ptr, names[i].len) == name) return i;
    return -1;
}

void arm_stage(Stage& s, bool want, KilnWrapStageFn fn) {
    if (!want) {
        if (s.handle) (void)g_world->game_program_unwrap(s.handle);
        s.handle = 0;
        return;
    }
    if (s.handle) return;
    const int32_t program = g_world->game_program_find(KILN_WORLD_CLIENT, ks(s.program));
    if (program < 0) return;  // the client world's directory is not read yet: asked again next step
    const int32_t component = slot_of(program, KILN_GAME_LIST_WRITE, "AnimationGraphComponent2");
    const int32_t system = slot_of(program, KILN_GAME_LIST_SYS_WRITE, s.system_name);
    const int32_t transform = slot_of(program, KILN_GAME_LIST_READ, "RenderTransform");
    if (component < 0 || system < 0 || (&s == &g_graph && transform < 0)) {
        fail_all(std::string("the game's ") + s.program + " no longer has the components Kiln reads");
        return;
    }
    s.component.store(component), s.system.store(system), s.transform.store(transform);
    const KilnResult rc = g_world->game_program_wrap(g_owner, KILN_WORLD_CLIENT, program, KILN_WRAP_AFTER, 0, fn, &s, &s.handle);
    if (rc == KILN_OK) {
        s.tries = 0;
        return;
    }
    s.handle = 0;
    if (rc == KILN_ERR_UNAVAILABLE || ++s.tries >= 5)
        fail_all(std::string("kiln.world cannot wrap ") + s.program + " here (" + std::to_string(static_cast<int>(rc)) + ")");
}

void check_stage(const Stage& s) {
    if (!s.handle) return;
    KilnGameWrapInfo info{};
    info.size = sizeof info;
    if (g_world->game_wrap_info(s.handle, &info) != KILN_OK) return;
    if (info.state == KILN_WRAP_REFUSED || info.state == KILN_WRAP_REMOVED || info.disabled != KILN_WRAP_OK)
        fail_all(std::string("the stage on ") + s.program + " stopped: " + (info.detail[0] ? info.detail : "refused or disabled"));
}

// kiln.types' layouts, once kiln.types is there.
void resolve_types() {
    if (g_types_tried) return;
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t) return;  // loads after some services: asked again next step
    g_types_tried = true;
    auto field = [&](const char* type, const char* name, uint32_t want, uint32_t* out) {
        uint64_t at = 0;
        uint32_t size = 0;
        if (!kiln::game_enum::field(t, type, name, &at, &size) || size != want) return false;
        *out = static_cast<uint32_t>(at);
        return true;
    };
    Reflected r;
    uint32_t transform = 0, position = 0, orientation = 0, scale = 0;
    uint64_t at = 0;
    uint32_t size = 0;
    const bool ok = field("keen::ecs::AnimationGraphComponent2", "animationGraphHandle", 4, &r.graph_handle) &&
                    field("keen::ecs::AnimationGraphComponent2", "renderPoseHandle", 4, &r.pose_handle) &&
                    kiln::game_enum::field(t, "keen::ecs::RenderTransform", "transform", &at, &size) &&
                    field("keen::WorldTransform", "position", 24, &position) &&
                    field("keen::WorldTransform", "orientation", 16, &orientation) &&
                    field("keen::WorldTransform", "scale", 12, &scale);
    if (!ok) {
        fail_all("the game's reflection does not have AnimationGraphComponent2 and RenderTransform as Kiln knows them");
        return;
    }
    transform = static_cast<uint32_t>(at);
    r.position = transform + position, r.orientation = transform + orientation, r.scale = transform + scale;
    // Where the game has put the hips on something they stay. Without these they follow the legs always.
    for (const char* state : {"Sitting", "Sleeping", "Dead", "Climbing", "ClimbingTransition", "Attached", "AttachedToHook", "HangGliding"})
        r.rests |= kiln::game_enum::bit(t, "keen::actor::StateFlag", state, 64);
    r.playing = static_cast<uint8_t>(kiln::game_enum::bit(t, "keen::actor::ActionSequenceFlags", "IsActive", 8));
    const auto actor = [&](const char* name, const Reflected::Actor& at) {
        const uint32_t bytes = kiln::game_enum::type_size(t, std::string("keen::ecs::") + name);
        for (uint32_t last : {at.state + 8, at.set + 8, at.unset + 8, at.plays + 1})
            if (last > bytes) return Reflected::Actor{};
        Reflected::Actor a = at;
        if (r.rests && r.playing && bytes <= kActorBytes) a.hash = g_world->component_hash(ks(name)), a.size = bytes;
        return a;
    };
    // the client's own actor: its base has the state, the running action sequence what that adds and takes away
    constexpr const char *kBase = "keen::ecs::BaseActor", *kPlayback = "keen::actor::ActionSequencePlaybackContext";
    Reflected::Actor own, sent;
    uint64_t action = 0, playback = 0;
    uint32_t bytes = 0;
    if (field(kBase, "currentState", 8, &own.state) && kiln::game_enum::field(t, kBase, "currentAction", &action, &bytes) &&
        kiln::game_enum::field(t, "keen::actor::ActionSequence", "playbackContext", &playback, &bytes) &&
        field(kPlayback, "setStateMask", 8, &own.set) && field(kPlayback, "unsetStateMask", 8, &own.unset) &&
        field(kPlayback, "state", 1, &own.plays)) {
        const uint32_t context = static_cast<uint32_t>(action + playback);
        own.set += context, own.unset += context, own.plays += context;
        r.actors[0] = actor("ClientActor", own);
    }
    constexpr const char* kSent = "keen::ecs::NetworkActor";
    if (field(kSent, "currentState", 8, &sent.state) && field(kSent, "setStateMask", 8, &sent.set) &&
        field(kSent, "unsetStateMask", 8, &sent.unset) && field(kSent, "currentActionState", 1, &sent.plays))
        r.actors[1] = actor("NetworkActor", sent);
    constexpr const char* kAttachment = "keen::ecs::EntityAttachment";
    if (field(kAttachment, "attachedToEntityId", 4, &r.attached_to)) {
        r.attachment_size = kiln::game_enum::type_size(t, kAttachment);
        if (r.attached_to + 4 <= r.attachment_size && r.attachment_size <= kActorBytes)
            r.attachment = g_world->component_hash(ks("EntityAttachment"));
    }
    if ((!r.actors[0].hash && !r.actors[1].hash) || !r.attachment)
        logf(KILN_LOG_INFO, "visuals: whether a character sits, rides, sleeps or climbs can't be read here in full: shorter or "
                            "longer legs may move the hips then too");
    g_types = r;
    g_types_ok.store(true, std::memory_order_release);
}

void KILN_CALL on_client_pre(const KilnTickInfo* tick, void*) {
    if (!tick) return;
    resolve_types();  // once: whether this game has what the rows need shows in the capabilities before the first of them
    if (!g_busy.load(std::memory_order_acquire)) return;  // nobody uses it, and nothing of ours is in the game
    std::lock_guard arm(g_arm_mu);
    if (g_fault.load(std::memory_order_acquire)) {
        fail_all("a read or write in the game faulted; bones stay the game's");
        arm_tap(false);
        arm_link(false);
        arm_stage(g_graph, false, &stage_graph);
        arm_stage(g_pose, false, &stage_pose);
        g_busy.store(false, std::memory_order_release);  // off for good
        return;
    }
    bool want_tap = false, want_link = false, want_lengths = false, has_live_lengths = false, watched = false, release = false;
    uint64_t session = 0;
    {
        std::lock_guard lock(g_mu);
        session = g_world->game_world_session(KILN_WORLD_CLIENT);
        if (session != g_session) {  // another world: nothing made of the old one's instances and poses stays
            g_session = session;
            g_lengths_wait = 0;
            g_live.clear(), g_meshes.clear(), g_seen.clear(), g_release.clear();
            publish_layers_locked();
            publish_meshes_locked();
        }
        const int64_t now = kbr::clock_ms();
        for (auto it = g_characters.begin(); it != g_characters.end();) {
            Character& c = it->second;
            if (c.watched_until && now > c.watched_until) {
                c.watched_until = 0;
                if (!c.silhouette) g_seen.erase(it->first);
            }
            if (!c.layered() && !c.watched()) {
                it = g_characters.erase(it);
                continue;
            }
            want_tap |= c.layered();
            want_link |= c.sized && c.sizes.any_thickness();
            want_lengths |= c.sized && c.sizes.any_length();
            watched |= c.watched();
            ++it;
        }
        for (const auto& [entity, live] : g_live)
            if (live.layer && live.layer->sized && live.layer->sizes.any_length()) {
                has_live_lengths = true;
                break;
            }
        std::erase_if(g_release, [](auto& kv) { return --kv.second == 0; });
        release = !g_release.empty();
        expire_locked(tick->step);
        publish_wanted_locked();
        // the last one is gone: everything goes out below, and nothing is looked at until somebody comes
        if (g_characters.empty() && !release && g_live.empty() && g_meshes.empty()) g_busy.store(false, std::memory_order_release);
    }
    const bool layer = g_layer_phase.load() == kOn && g_types_ok.load();
    want_tap &= layer;
    want_link &= layer && g_size_phase.load() == kOn;
    watched &= layer;
    release &= layer;
    arm_stage(g_graph, want_tap || watched || release, &stage_graph);
    arm_stage(g_pose, want_link || watched, &stage_pose);
    arm_tap(want_tap);
    arm_link(want_link);
    if (!g_said_lengths && g_drew_lengths.load(std::memory_order_acquire)) {
        g_said_lengths = true;
        logf(KILN_LOG_INFO, "visuals: body proportions draw lengths here");
    } else if (want_lengths && layer && session && (has_live_lengths || !g_graph.handle) &&
               !g_drew_lengths.load(std::memory_order_acquire) && !g_warned_lengths.load(std::memory_order_relaxed)) {
        if (++g_lengths_wait >= kLengthsWarnSteps && !g_warned_lengths.exchange(true, std::memory_order_acq_rel)) {
            if (g_reject_state.load(std::memory_order_acquire) == 2) {
                logf(KILN_LOG_WARN,
                     "visuals: body proportions lengths were asked for, but can't be drawn: the game's pose stack did not match "
                     "(depth=%llu, stride=%llu, frame=%llu, hierarchy_joints=%u, flags=0x%x)",
                     static_cast<unsigned long long>(g_rej_depth.load(std::memory_order_relaxed)),
                     static_cast<unsigned long long>(g_rej_stride.load(std::memory_order_relaxed)),
                     static_cast<unsigned long long>(g_rej_frame.load(std::memory_order_relaxed)),
                     g_rej_hjoints.load(std::memory_order_relaxed), g_rej_flags.load(std::memory_order_relaxed));
            } else if (g_wrong_pass_state.load(std::memory_order_acquire) == 2) {
                logf(KILN_LOG_WARN,
                     "visuals: body proportions lengths were asked for, but can't be drawn: the pose tap saw pass %u while the "
                     "instance expected pass %u",
                     static_cast<unsigned>(g_wrong_pass.load(std::memory_order_relaxed)),
                     static_cast<unsigned>(g_want_pass.load(std::memory_order_relaxed)));
            } else if (has_live_lengths) {
                logf(KILN_LOG_WARN,
                     "visuals: body proportions lengths were asked for, but can't be drawn: the pose tap was not reached");
            } else {
                logf(KILN_LOG_WARN,
                     "visuals: body proportions lengths were asked for, but can't be drawn: the client animation graph stage was not attached");
            }
        }
    } else if (!want_lengths || !session || (!has_live_lengths && g_graph.handle)) {
        g_lengths_wait = 0;
    }
    if (++g_pre % kCheckEvery == 0) {
        check_stage(g_graph);
        check_stage(g_pose);
    }
}

// ---- kiln.internal.bone_layer ----
template <class Row>
bool copy_rows(const Row* rows, uint32_t count, uint32_t row_size, std::vector<Row>* out) {
    if (count && (!rows || row_size < sizeof(Row))) return false;
    out->resize(count);
    for (uint32_t i = 0; i < count; ++i)
        std::memcpy(&(*out)[i], reinterpret_cast<const uint8_t*>(rows) + size_t{i} * row_size, sizeof(Row));
    return true;
}

// The shared part of the three lists of one character: validation before, `put` under the lock.
template <class Put>
KilnResult put_rows(KilnOwner owner, uint32_t entity, uint32_t count, const std::atomic<int>& phase, Put&& put) {
    if (count && kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (count && phase.load() != kOn) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mu);
    Character* c = nullptr;
    if (count) {
        c = &character_locked(entity);
    } else {
        const auto found = g_characters.find(entity);
        if (found == g_characters.end()) return KILN_OK;
        c = &found->second;
    }
    put(*c);
    changed_locked(entity);
    return KILN_OK;
}

KilnResult KILN_CALL api_clips(KilnOwner owner, const KilnBoneClipFile* files, uint32_t count, uint32_t row_size) {
    std::vector<KilnBoneClipFile> rows;
    if (!owner || !copy_rows(files, count, row_size, &rows)) return KILN_ERR_INVALID_ARGUMENT;
    for (const KilnBoneClipFile& f : rows)
        if (!f.clip || !f.bytes) return KILN_ERR_INVALID_ARGUMENT;
    if (count && kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (count && g_layer_phase.load() != kOn) return KILN_ERR_UNAVAILABLE;
    auto read = std::make_shared<Clips>();
    for (const KilnBoneClipFile& f : rows) {
        auto clip = std::make_shared<kbc::Clip>();
        const std::string name = f.name.ptr && f.name.len ? std::string(f.name.ptr, f.name.len) : "number " + std::to_string(f.clip);
        const char* why = "";
        if (kbc::Clip::parse(f.bytes, static_cast<size_t>(f.size), *clip, &why)) {
            clip->name = name;
            (*read)[f.clip] = std::move(clip);
        } else {
            logf(KILN_LOG_WARN, "visuals: the bone clip %.200s is left out: %s", name.c_str(), why);
        }
    }
    std::lock_guard lock(g_mu);
    g_clips = std::move(read);
    g_clips_owner = owner;
    ++g_versions;
    for (auto& [entity, c] : g_characters) c.version = g_versions;
    return KILN_OK;
}

KilnResult KILN_CALL api_playing(KilnOwner owner, uint32_t entity, const KilnBoneClipRow* rows, uint32_t count,
                                 uint32_t row_size) {
    std::vector<KilnBoneClipRow> in;
    if (!owner || !entity || !copy_rows(rows, count, row_size, &in)) return KILN_ERR_INVALID_ARGUMENT;
    for (const KilnBoneClipRow& r : in)
        if (!usable(r)) return KILN_ERR_INVALID_ARGUMENT;
    return put_rows(owner, entity, count, g_layer_phase,
                    [&](Character& c) { c.playing = std::move(in), c.playing_owner = owner; });
}

KilnResult KILN_CALL api_turns(KilnOwner owner, uint32_t entity, const KilnBoneTurnRow* rows, uint32_t count,
                               uint32_t row_size) {
    std::vector<KilnBoneTurnRow> in;
    if (!owner || !entity || !copy_rows(rows, count, row_size, &in)) return KILN_ERR_INVALID_ARGUMENT;
    for (const KilnBoneTurnRow& r : in)
        if (!usable(r)) return KILN_ERR_INVALID_ARGUMENT;
    std::erase_if(in, [](const KilnBoneTurnRow& r) { return r.set != 0; });  // a mod's own bones are not drawn here
    return put_rows(owner, entity, static_cast<uint32_t>(in.size()), g_layer_phase,
                    [&](Character& c) { c.turns = std::move(in), c.turns_owner = owner; });
}

KilnResult KILN_CALL api_proportions(KilnOwner owner, uint32_t entity, const KilnBoneSizeRow* rows, uint32_t count,
                                     uint32_t row_size) {
    std::vector<KilnBoneSizeRow> in;
    if (!owner || !entity || !copy_rows(rows, count, row_size, &in)) return KILN_ERR_INVALID_ARGUMENT;
    Sizes sizes;
    for (const KilnBoneSizeRow& r : in)
        if (!sizes.set(r.joint, r.length, r.thickness)) return KILN_ERR_INVALID_ARGUMENT;
    const KilnResult rc = put_rows(owner, entity, sizes.any() ? count : 0, g_size_phase, [&](Character& c) {
        c.sized = sizes.any(), c.sizes = sizes, c.sizes_owner = owner;
        if (g_meshes.erase(entity)) publish_meshes_locked();  // the next step's stage makes them of the new sizes
    });
    if (rc == KILN_ERR_UNAVAILABLE && sizes.any_length() && !g_warned_lengths.exchange(true, std::memory_order_acq_rel))
        logf(KILN_LOG_WARN, "visuals: body proportions lengths were asked for, but can't be drawn here (visuals.body_proportions is off)");
    return rc;
}

KilnResult KILN_CALL api_drawn(uint32_t entity, uint32_t joint, KilnBoneDrawn* out) {
    if (!entity || joint >= kJoints || !out) return KILN_ERR_INVALID_ARGUMENT;
    if (g_layer_phase.load() != kOn) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mu);
    Character& c = character_locked(entity);
    const int64_t now = kbr::clock_ms();
    const bool fresh = !c.watched_until;
    c.watched_until = now + kWatchMs;
    if (fresh) publish_wanted_locked();
    const auto seen = g_seen.find(entity);
    if (seen == g_seen.end() || !seen->second.placed || seen->second.matrices.empty() || now - seen->second.when > kWatchMs)
        return KILN_ERR_NOT_FOUND;
    drawn_of(seen->second.at, seen->second.matrices.data() + size_t{joint} * kMatrixFloats,
             seen->second.locals.data() + size_t{joint} * (kLocalBytes / sizeof(float)), out);
    return KILN_OK;
}

// The render store exports the hierarchy's joint count. Only the animation stack pads it to four.
uint32_t KILN_CALL api_silhouette(uint32_t entity, double* position, float* rotation, float* scale,
                                 float* matrices, uint32_t capacity) {
    if (!entity) return 0;
    std::lock_guard lock(g_mu);
    if (!matrices) {
        auto found = g_characters.find(entity);
        if (found != g_characters.end() && found->second.silhouette) {
            found->second.silhouette = false;
            if (!found->second.watched()) g_seen.erase(entity);
            publish_wanted_locked();
        }
        return 0;
    }
    if (!position || !rotation || !scale || capacity < kJoints || g_layer_phase.load() != kOn) return 0;
    auto& c = character_locked(entity);
    if (!c.silhouette) {
        c.silhouette = true;
        publish_wanted_locked();
    }
    const auto seen = g_seen.find(entity);
    if (seen == g_seen.end() || !seen->second.placed || seen->second.matrices.size() != kJoints * kMatrixFloats ||
        kbr::clock_ms() - seen->second.when > kWatchMs) return 0;
    const auto& at = seen->second.at;
    std::copy_n(at.position, 3, position);
    rotation[0] = at.turn.x, rotation[1] = at.turn.y, rotation[2] = at.turn.z, rotation[3] = at.turn.w;
    scale[0] = at.scale.x, scale[1] = at.scale.y, scale[2] = at.scale.z;
    std::copy(seen->second.matrices.begin(), seen->second.matrices.end(), matrices);
    return kJoints;
}

KilnResult KILN_CALL api_status(KilnBoneStatus* out) {
    if (!out || out->size < sizeof(KilnBoneStatus)) return KILN_ERR_INVALID_ARGUMENT;
    KilnBoneStatus s{};
    s.size = out->size;
    if (g_layer_phase.load() == kOn) s.flags |= KILN_BONE_STATUS_LAYER;
    if (g_size_phase.load() == kOn) s.flags |= KILN_BONE_STATUS_PROPORTIONS;
    if (g_tap_on.load()) s.flags |= KILN_BONE_STATUS_TAPPED;
    if (g_link_on.load()) s.flags |= KILN_BONE_STATUS_HOOKED;
    if (g_fault.load()) s.flags |= KILN_BONE_STATUS_FAULTED;
    if (kps::preview_draws()) s.flags |= KILN_BONE_STATUS_PREVIEW;
    s.poses = g_poses.load();
    s.matrices = g_matrices.load();
    {
        std::lock_guard lock(g_mu);
        for (const auto& [entity, c] : g_characters) s.characters += c.layered();
        s.clips = static_cast<uint32_t>(g_clips->size());
    }
    std::memcpy(out, &s, sizeof s);
    return KILN_OK;
}

const KilnBoneLayerApi kTable{{sizeof(KilnBoneLayerApi), KILN_BONE_LAYER_VERSION},
                              &api_clips, &api_playing, &api_turns, &api_drawn, &api_proportions, &api_status, &api_silhouette,
                              &kps::preview_set};

bool cst(const char* name, uint32_t* out) {
    int64_t v = -1;
    if (!g_api || !g_api->constant || g_api->constant(ks(name), &v) != KILN_OK || v < 0 || v > UINT32_MAX) return false;
    *out = static_cast<uint32_t>(v);
    return true;
}
bool feat(const char* name) { return g_api && g_api->feature && g_api->feature(ks(name)); }
bool sym(const char* name, uintptr_t* out) { return g_api && g_api->symbol && g_api->symbol(ks(name), out) == KILN_OK && *out; }

bool held(const char* row) {
    if (!g_caps || !kiln_caps_held(g_caps, ks(row))) return false;
    report(row, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "held by the client gate");
    return true;
}

// Why the layer cannot run here; empty: it can.
std::string layer_missing() {
    if (!feat("visuals.bone_layer") || !PoseTap::is_resolved())
        return "sigdb feature visuals.bone_layer is off on this build";
    uintptr_t instance = 0;
    Layout& l = g_layout;
    if (!sym("anim/GraphInstance", &instance) || !cst("anim/stack.depth", &l.stack_depth) ||
        !cst("anim/stack.joints", &l.stack_joints) || !cst("anim/stack.frame", &l.stack_frame) ||
        !cst("anim/stack.buffer", &l.stack_buffer) || !cst("anim/hierarchy.count", &l.hierarchy_count) ||
        !cst("anim/hierarchy.parents", &l.hierarchy_parents) || !cst("anim/instance.two_pass", &l.two_pass) ||
        !cst("anim/instance.force", &l.force))
        return "the signatures of visuals.bone_layer are incomplete";
    g_instance_of = reinterpret_cast<InstanceFn>(instance);
    return {};
}

std::string sizes_missing() {
    StoreLayout& s = g_store_layout;
    if (!feat("visuals.body_proportions") || !sym("anim/PoseMatrices", &g_matrices_fn) ||
        !cst("anim/scene.shard_shift", &s.shard_shift) || !cst("anim/scene.slot_mask", &s.slot_mask) ||
        !cst("anim/scene.shard_count", &s.shard_count) || !cst("anim/scene.shards", &s.shards) ||
        !cst("anim/scene.shard_size_shift", &s.shard_size_shift) || !cst("anim/scene.shard_slots", &s.shard_slots) ||
        !cst("anim/scene.shard_entries", &s.shard_entries) || !cst("anim/scene.entry_stride", &s.entry_stride) ||
        !cst("anim/scene.entry_pose", &s.entry_pose) || !cst("anim/pose.start", &s.pose_start) ||
        !cst("anim/pose.count", &s.pose_count) || !cst("anim/scene.locals", &s.locals) ||
        !cst("anim/scene.matrices", &s.matrices) || !cst("anim/render_scene.poses", &g_render_scene_poses) ||
        s.shard_size_shift > 16)
        return "sigdb feature visuals.body_proportions is off on this build";
    g_hooks = kiln::hooks_v2(g_api);
    if (!g_hooks || !g_hooks->revoke) return "kiln.hooks v2 is unavailable";
    return {};
}

}  // namespace

bool layer_draws_sizes() { return g_size_phase.load() == kOn; }

bool joint_matrix(const void* scene, uint32_t pose, uint32_t joint, float* matrix) {
    if (!scene || !pose || joint >= kJoints || !matrix || !layer_draws_sizes()) return false;
    bool copied = false;
    return guarded([&] {
        const auto* store = read<const uint8_t*>(static_cast<const uint8_t*>(scene) + g_render_scene_poses);
        PoseRecord record;
        if (find_pose(store, pose, g_store_layout, &record) && record.joints == kJoints && record.matrices) {
            std::memcpy(matrix, record.matrices + size_t{joint} * kMatrixBytes, kMatrixBytes);
            copied = true;
        }
    }) && copied;
}

void layer_init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
}

KilnResult layer_register(const KilnApi* api, KilnOwner owner) {
    return api->register_service(owner, KilnStr{KILN_BONE_LAYER_SERVICE, sizeof(KILN_BONE_LAYER_SERVICE) - 1}, &kTable);
}

void layer_ready(const KilnCapsApi* caps, const KilnWorldApi* world) {
    g_caps = caps;
    if (g_api->size >= offsetof(KilnApi, side) + sizeof g_api->side && g_api->side && g_api->side() == KILN_SIDE_SERVER) {
        report(kLayerRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client drawing only");
        report(kSizeRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "client drawing only");
        return;
    }
    const bool layer_held = held(kLayerRow), sizes_held = held(kSizeRow);
    if (layer_held) {
        // lengths are laid into the pose by the layer's tap: without it there are no proportions
        if (!sizes_held) report(kSizeRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "visuals.bone_layer is held by the client gate");
        return;
    }
    const auto both = [&](uint32_t reason, const std::string& why) {
        report(kLayerRow, KILN_CAP_UNAVAILABLE, reason, why);
        if (!sizes_held) report(kSizeRow, KILN_CAP_UNAVAILABLE, reason, why);
    };
    if (!world || world->header.size < offsetof(KilnWorldApi, game_world_session) + sizeof(void*) || !world->game_program_find ||
        !world->game_program_list || !world->game_program_wrap || !world->game_program_unwrap || !world->game_slice_iterate ||
        !world->game_slice_slot || !world->game_wrap_info || !world->entity_open || !world->ecs_snapshot || !world->component_hash)
        return both(KILN_CAP_REASON_SERVICE_MISSING, "kiln.world is missing or older than the client-world wraps");
    if (const std::string why = layer_missing(); !why.empty()) return both(KILN_CAP_REASON_SYMBOL_MISSING, why);
    g_world = world;
    if (g_api->subscribe_world_tick(g_owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &on_client_pre, nullptr, &g_pre_sub) != KILN_OK)
        return both(KILN_CAP_REASON_SERVICE_MISSING, "the client world's tick could not be subscribed");
    g_layer_phase.store(kOn);
    report(kLayerRow, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    if (sizes_held) return;
    if (const std::string why = sizes_missing(); !why.empty()) {
        g_size_phase.store(kFailed);
        report(kSizeRow, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, why);
        return;
    }
    g_size_phase.store(kOn);
    report(kSizeRow, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    kps::preview_ready(caps, {g_api, g_owner, g_hooks, &g_layout, &g_store_layout, g_render_scene_poses, g_matrices_fn});
}

void layer_retire(KilnOwner owner) {
    if (!owner) return;
    kps::preview_retire(owner);
    std::lock_guard lock(g_mu);
    if (g_clips_owner == owner) g_clips = std::make_shared<const Clips>(), g_clips_owner = 0;
    std::vector<uint32_t> changed;
    for (auto& [entity, c] : g_characters) {
        bool mine = false;
        if (c.playing_owner == owner && !c.playing.empty()) c.playing.clear(), mine = true;
        if (c.turns_owner == owner && !c.turns.empty()) c.turns.clear(), mine = true;
        if (c.sizes_owner == owner && c.sized) c.sized = false, c.sizes = Sizes{}, mine = true;
        if (mine) changed.push_back(entity);
    }
    for (uint32_t entity : changed) changed_locked(entity);
}

void layer_unload() {
    kps::preview_unload();
    g_tap_on.store(false, std::memory_order_release);
    g_link_on.store(false, std::memory_order_release);
    g_types_ok.store(false, std::memory_order_release);
    if (g_pre_sub && g_api && g_api->unsubscribe) (void)g_api->unsubscribe(g_pre_sub);
    g_pre_sub = 0;
    std::lock_guard arm(g_arm_mu);
    arm_tap(false);
    arm_link(false);
    if (g_world) {
        arm_stage(g_graph, false, &stage_graph);
        arm_stage(g_pose, false, &stage_pose);
    }
    g_drew_lengths.store(false, std::memory_order_release);
    g_warned_lengths.store(false, std::memory_order_release);
    g_reject_state.store(0, std::memory_order_release);
    g_wrong_pass_state.store(0, std::memory_order_release);
    g_lengths_wait = 0;
    g_said_lengths = false;
    std::lock_guard lock(g_mu);
    g_characters.clear(), g_live.clear(), g_meshes.clear(), g_seen.clear(), g_release.clear();
    g_clips = std::make_shared<const Clips>();
    g_busy.store(false, std::memory_order_release);
}

}  // namespace kbl
