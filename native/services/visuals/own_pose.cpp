// SPDX-License-Identifier: MIT
// gate: binder visuals (poses for the bone sets of mods: the graph and pose handle of AnimationGraphComponent2 and a
// character's RenderTransform are read, and the game's own pose calls made, in one stage on its pose program)
// gate: raw-function ownpose/Create, Submit, Release, GraphInstance, GraphJoints and GraphReady are called, never hooked,
// and have no gameFunctions row
// The game side of own_pose_core.h (kiln.internal.own_bones). update_animation_graph_pose_2 is the client program that
// reads every character's animation graph, makes its pose when it has none and submits its finished joints. A stage
// after it does the same for the extra poses: on the client world's thread, where the game itself makes these calls.
// The stage is in the program only while something wants a pose, and the game is not touched before that.

#include "own_pose.h"
#include "own_pose_service.h"

#include <algorithm>
#include <atomic>
#include <cstdarg>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <type_traits>
#include <utility>
#include <vector>

#include "bone_run.h"
#include "kiln_game_enum.hpp"
#include "own_pose_core.h"
#include "seh.h"
#include "services/kiln_own_bones.h"

namespace kop {
namespace {

constexpr const char* kCap = "visuals.own_bones";
constexpr const char* kProgram = "update_animation_graph_pose_2";
constexpr uintptr_t kMinUser = 0x10000;  // kiln-game-value: not a game value: Win64 null-guard page floor
// kiln-game-value: not a game value: steps with nothing wanted before the stage goes out of the program again, and how many
// lookups of a pose pass between two looks at whether the stage still runs
constexpr uint64_t kIdleSteps = 600, kLookEvery = 1024;

static_assert(sizeof(ClipRow) == sizeof(KilnOwnBonesClip) && offsetof(ClipRow, fade_out) == offsetof(KilnOwnBonesClip, fade_out) &&
                  offsetof(ClipRow, start_ms) == offsetof(KilnOwnBonesClip, start_ms) &&
                  offsetof(ClipRow, end_ms) == offsetof(KilnOwnBonesClip, end_ms),
              "a clip row is the ABI's");
static_assert(sizeof(TurnRow) == sizeof(KilnOwnBonesTurn) && offsetof(TurnRow, order) == offsetof(KilnOwnBonesTurn, order) &&
                  offsetof(TurnRow, turn) == offsetof(KilnOwnBonesTurn, turn) &&
                  offsetof(TurnRow, scale) == offsetof(KilnOwnBonesTurn, scale),
              "a turn row is the ABI's");
static_assert(int{kbc::kTurn} == int{KILN_OWN_BONES_TURN} && int{kbc::kPlace} == int{KILN_OWN_BONES_PLACE} &&
                  int{kbc::kSize} == int{KILN_OWN_BONES_SIZE} && int{kbc::kReplaces} == int{KILN_OWN_BONES_REPLACES},
              "the flags are the ABI's");

// The game's calls (sigdb ownpose/..., client). A pose is a numbered slot of the render scene's table with a generation:
// releasing or filling a stale one does nothing.
struct Span {
    const Joint* data;
    uint64_t count;
};
using CreateFn = uint32_t (*)(void* scene, const Uuid* skeleton, const Uuid* cloth_collider);  // 0: refused
using SubmitFn = void (*)(void* scene, uint32_t pose, const Span* joints);  // another count than the skeleton's: ignored
using ReleaseFn = void (*)(void* scene, uint32_t pose);
using GraphInstanceFn = void* (*)(void* graph_system, uint32_t graph);
using GraphJointsFn = Span* (*)(Span* out, void* instance);
using GraphReadyFn = uint8_t (*)(void* instance);

struct Calls {
    CreateFn create = nullptr;
    SubmitFn submit = nullptr;
    ReleaseFn release = nullptr;
    GraphInstanceFn instance = nullptr;
    GraphJointsFn joints = nullptr;
    GraphReadyFn ready = nullptr;
} g_calls;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnCapsApi* g_caps = nullptr;
const KilnWorldApi* g_world = nullptr;
bool g_server = false;
std::atomic<bool> g_supported{false};  // ready(): the calls and kiln.world's stages; off for good after a refusal
std::atomic<bool> g_installed{false};
std::atomic<bool> g_posted{false};  // sync_stage waits for the client world's next step
std::atomic<bool> g_off_thread{false};  // told once
std::atomic<bool> g_fault{false};  // a call or read in the game faulted: it isn't called again
std::atomic<uint64_t> g_asks{0};
std::atomic<uint64_t> g_crowded{0};  // the last step a character was left over in, plus one
std::atomic<uint32_t> g_waited{0};

Table& g_table = *new Table();  // never destroyed: the program's threads may outlive the plugin's statics

std::mutex g_mu;  // the stage and the layouts
KilnHandle g_wrap = 0;
// Set before the stage is wrapped in, read by it: the program's list positions and the component's fields.
std::atomic<int32_t> g_component_slot{-1}, g_system_slot{-1}, g_scene_slot{-1};
std::atomic<uint32_t> g_graph_at{0}, g_pose_at{0};
std::atomic<uint64_t> g_idle_since{0};
struct Transform {
    bool tried = false, ok = false;
    uint32_t hash = 0, size = 0, position = 0, orientation = 0, scale = 0;
} g_transform;  // keen::ecs::RenderTransform, for where a bone is in the world; g_mu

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

// Table's Game for one character of a slice. The table's lock is held around every call here, so none may leave by a fault.
struct Game {
    template <class F>
    static bool in_game(F&& f) {
        if (g_fault.load(std::memory_order_acquire)) return false;
        if (kbr::guarded(f)) return true;
        g_fault.store(true, std::memory_order_release);
        return false;
    }

    void* scene = nullptr;
    void* system = nullptr;
    uintptr_t component = 0;  // the character's AnimationGraphComponent2

    uint32_t normal_pose() const {
        uint32_t pose = 0;
        return component && read(component + g_pose_at.load(std::memory_order_relaxed), &pose) ? pose : 0;
    }
    uint32_t joints(Joint* out, uint32_t capacity) const {
        uint32_t graph = 0;
        if (!component || !system || !read(component + g_graph_at.load(std::memory_order_relaxed), &graph) || !graph) return 0;
        Span span{};
        if (!in_game([&] {
                void* instance = g_calls.instance(system, graph);
                if (instance && g_calls.ready(instance)) g_calls.joints(&span, instance);
            }))
            return 0;
        if (!span.data || !span.count || span.count > UINT32_MAX) return 0;
        if (span.count <= capacity &&
            !kvis::seh::copy_in(reinterpret_cast<uintptr_t>(span.data), out, static_cast<size_t>(span.count) * sizeof *out))
            return 0;
        return static_cast<uint32_t>(span.count);
    }
    uint32_t create(const Uuid& skeleton, const Uuid& cloth) const {
        uint32_t pose = 0;
        return in_game([&] { pose = g_calls.create(scene, &skeleton, &cloth); }) ? pose : 0;
    }
    void submit(uint32_t pose, const Joint* joints, uint32_t count) const {
        const Span span{joints, count};
        (void)in_game([&] { g_calls.submit(scene, pose, &span); });
    }
    void release(uint32_t pose) const {
        (void)in_game([&] { g_calls.release(scene, pose); });
    }
};

// Who a walk over the slice updates. While the time of a step isn't enough for all, the ones that waited longest come first.
enum class Walk { All, Longest, Others };

struct Pass {
    KilnGameSlice* slice;
    uint64_t session;
    Walk walk = Walk::All;
    uint64_t oldest = 0;  // the step the longest waiting one was updated in
    uint32_t left = 0;    // characters there was no time for
    bool any = false;     // one was updated: the first always is, however long it takes, or it would never get its turn
    kbr::Clock::time_point began = kbr::Clock::now();
    Game game{};
    std::vector<Joint> scratch{};
};

void post_sync();

uint32_t KILN_CALL stage_entity(uint64_t* iter, uint32_t, KilnEntity entity, void* user) {
    Pass& p = *static_cast<Pass*>(user);
    uint32_t size = 0;
    uint8_t writable = 0;
    const auto slot = [&](int32_t list, const std::atomic<int32_t>& i) {
        return g_world->game_slice_slot(p.slice, iter, list, i.load(std::memory_order_relaxed), &size, &writable);
    };
    if (!p.game.scene) {
        p.game.scene = slot(KILN_GAME_LIST_SYS_WRITE, g_scene_slot);
        p.game.system = slot(KILN_GAME_LIST_SYS_READ, g_system_slot);
        if (!p.game.scene || !p.game.system) return 1;
        g_table.begin_step(p.game, p.slice->step, p.session, reinterpret_cast<uintptr_t>(p.game.scene));
    }
    if (!g_table.has(entity)) return 0;
    g_table.seen(entity, p.slice->step);
    if (p.walk != Walk::All) {
        const uint64_t updated = g_table.updated(entity);
        if (p.walk == Walk::Longest ? updated != p.oldest : updated == p.slice->step) return 0;
    }
    if (p.any && kbr::Clock::now() - p.began > kbr::kSliceTime) {
        p.left += p.walk != Walk::Longest;  // the second walk comes to it again
        return 0;
    }
    p.game.component = reinterpret_cast<uintptr_t>(slot(KILN_GAME_LIST_WRITE, g_component_slot));
    g_table.update(p.game, entity, kbr::clock_ms(), p.scratch);
    p.any = true;
    return g_fault.load(std::memory_order_acquire) ? 1 : 0;
}

uint64_t longest_waiting(const KilnGameSlice* slice) {
    uint64_t oldest = ~uint64_t{0};
    const auto* id = reinterpret_cast<const uint8_t*>(slice->entity_ids);
    for (uint32_t i = 0; id && i < slice->count; ++i, id += slice->entity_stride) {
        uint32_t entity = 0;
        std::memcpy(&entity, id, sizeof entity);
        oldest = std::min(oldest, g_table.updated(entity));
    }
    return oldest;
}

// What a player or a mod's author should know, each once.
void say_what_is_left_out(const Pass& p) {
    for (const std::string& set : g_table.refused_sets())
        logf(KILN_LOG_WARN, "own bones: the game made no pose for the bone set %.200s (no room, or a skeleton it can't open): "
                            "what a mod puts on it isn't drawn. Kiln keeps trying", set.c_str());
    if (!p.left) return;
    g_crowded.store(p.slice->step + 1, std::memory_order_relaxed);
    const uint32_t waited = g_waited.fetch_add(p.left, std::memory_order_relaxed);
    if (waited < kbr::kSayWaiting && waited + p.left >= kbr::kSayWaiting)
        logf(KILN_LOG_WARN, "own bones: more characters with mods' own bones are here than a step has time for (%d us): their "
                            "bones move less often. Bone sets: %.250s",
             static_cast<int>(kbr::kSliceTime.count()), g_table.wanted_sets().c_str());
}

void KILN_CALL on_stage(KilnGameSlice* slice, void*) {
    if (!g_installed.load(std::memory_order_acquire) || g_fault.load(std::memory_order_acquire) || !slice ||
        slice->world_kind != KILN_WORLD_CLIENT || !slice->count)
        return;
    // the program is chunked and pinned: its slices run one after another on the client world's thread
    if (!slice->thread_is_world) {
        if (!g_off_thread.exchange(true))
            logf(KILN_LOG_WARN, "own bones: the game runs its pose program off the client world's thread here; mods' own "
                                "bones don't move");
        return;
    }
    if (g_table.idle()) {
        uint64_t since = g_idle_since.load(std::memory_order_relaxed);
        if (!since) g_idle_since.store(slice->step, std::memory_order_relaxed);
        else if (slice->step - since >= kIdleSteps) post_sync();
        return;
    }
    g_idle_since.store(0, std::memory_order_relaxed);
    Pass pass{slice, g_world->game_world_session(KILN_WORLD_CLIENT)};
    if (const uint64_t last = g_crowded.load(std::memory_order_relaxed); last == slice->step || last == slice->step + 1) {
        pass.walk = Walk::Longest;
        pass.oldest = longest_waiting(slice);
        (void)g_world->game_slice_iterate(slice, &stage_entity, &pass);
        pass.walk = Walk::Others;
    }
    (void)g_world->game_slice_iterate(slice, &stage_entity, &pass);
    if (g_fault.load(std::memory_order_acquire)) return post_sync();
    say_what_is_left_out(pass);
}

// g_mu held. The stage can't go in on this game: off for the session, and the row says why.
void give_up(uint32_t reason, const char* text) {
    g_supported.store(false, std::memory_order_release);
    report(KILN_CAP_UNAVAILABLE, reason, text);
    logf(KILN_LOG_WARN, "own bones: %s; mods' own bones are off", text);
}

int32_t slot_of(int32_t program, int32_t list, const char* name) {
    KilnStr names[32]{};
    const int32_t n = g_world->game_program_list(KILN_WORLD_CLIENT, program, list, names, 32);
    for (int32_t i = 0; i < n && i < 32; ++i)
        if (std::string_view(names[i].ptr, names[i].len) == name) return i;
    return -1;
}

// g_mu held. Not in yet for a reason that may pass (no kiln.types or no programs yet): the next pose_for asks again.
void install() {
    const KilnTypesApi* types = kiln::game_enum::types(g_api);
    if (!types) return;
    constexpr const char* kComponent = "keen::ecs::AnimationGraphComponent2";
    uint64_t graph = 0, pose = 0;
    uint32_t graph_size = 0, pose_size = 0;
    if (!kiln::game_enum::field(types, kComponent, "animationGraphHandle", &graph, &graph_size) ||
        !kiln::game_enum::field(types, kComponent, "renderPoseHandle", &pose, &pose_size) || graph_size != 4 || pose_size != 4)
        return give_up(KILN_CAP_REASON_SYMBOL_MISSING, "the game's animation graph component is not laid out as Kiln knows it");
    const int32_t program = g_world->game_program_find(KILN_WORLD_CLIENT, ks(kProgram));
    if (program < 0) return;
    const int32_t component = slot_of(program, KILN_GAME_LIST_WRITE, "AnimationGraphComponent2");
    const int32_t system = slot_of(program, KILN_GAME_LIST_SYS_READ, "AnimationGraphSystem");
    const int32_t scene = slot_of(program, KILN_GAME_LIST_SYS_WRITE, "RenderScene");
    if (component < 0 || system < 0 || scene < 0)
        return give_up(KILN_CAP_REASON_SYMBOL_MISSING, "the game's pose program no longer has the lists Kiln reads");
    g_component_slot.store(component);
    g_system_slot.store(system);
    g_scene_slot.store(scene);
    g_graph_at.store(static_cast<uint32_t>(graph));
    g_pose_at.store(static_cast<uint32_t>(pose));
    g_idle_since.store(0);
    g_installed.store(true, std::memory_order_release);
    const KilnResult rc = g_world->game_program_wrap(g_owner, KILN_WORLD_CLIENT, program, KILN_WRAP_AFTER, 0, &on_stage,
                                                     nullptr, &g_wrap);
    if (rc == KILN_OK) return;
    g_wrap = 0;
    g_installed.store(false, std::memory_order_release);
    if (rc == KILN_ERR_UNAVAILABLE)
        give_up(KILN_CAP_REASON_SERVICE_MISSING, "kiln.world can't add to the client world's programs here "
                                                 "(systems.wraps.client is off)");
}

// g_mu held.
void remove_stage() {
    g_installed.store(false, std::memory_order_release);
    if (g_wrap && g_world) (void)g_world->game_program_unwrap(g_wrap);
    g_wrap = 0;
}

// The client world's thread, before its step: the stage goes in when something is wanted and out when nothing is.
void KILN_CALL sync_stage(void*) {
    std::lock_guard lock(g_mu);
    g_posted.store(false, std::memory_order_release);
    if (!g_supported.load(std::memory_order_acquire)) return;
    std::string stopped;
    KilnGameWrapInfo info{};
    info.size = sizeof info;
    if (g_fault.load(std::memory_order_acquire))
        stopped = "a call or read in the game faulted";
    else if (g_wrap && g_world->game_wrap_info(g_wrap, &info) == KILN_OK &&
             (info.state == KILN_WRAP_REFUSED || info.state == KILN_WRAP_REMOVED || info.disabled != KILN_WRAP_OK))
        stopped = std::string("the stage stopped: ") + (info.detail[0] ? info.detail : "refused or disabled");
    if (!stopped.empty()) {
        give_up(KILN_CAP_REASON_FAULTED, stopped.c_str());
        remove_stage();
        g_table.forget_all();
        return;
    }
    if (g_table.idle()) remove_stage();
    else if (!g_wrap) install();
}

// Any thread, also inside another stage: kiln.world's wrap calls are refused there.
void post_sync() {
    if (g_posted.exchange(true, std::memory_order_acq_rel)) return;
    if (!g_api || !g_api->post_world || g_api->post_world(g_owner, KILN_WORLD_CLIENT, &sync_stage, nullptr) != KILN_OK)
        g_posted.store(false, std::memory_order_release);
}

// ---------------------------------------------------------------- kiln.internal.own_bones

// Row i of a caller's list, of which this version knows the first sizeof(T) bytes.
template <class T>
T row_of(const void* rows, uint32_t i, uint32_t row_size) {
    T out;
    std::memcpy(&out, static_cast<const uint8_t*>(rows) + size_t{i} * row_size, sizeof out);
    return out;
}
bool bad_list(const void* rows, uint32_t count, uint32_t row_size, size_t need) {
    return count && (!rows || row_size < need);
}
std::string name_of(const KilnOwnBonesFile& f) {
    return f.name.ptr && f.name.len ? std::string(f.name.ptr, f.name.len) : "number " + std::to_string(f.number);
}
bool bad_file(const KilnOwnBonesFile& f) { return !f.number || !f.bytes || f.size > kbc::kMaxBytes; }

KilnResult KILN_CALL set_sets(KilnOwner owner, const KilnOwnBonesFile* files, uint32_t count, uint32_t row_size) {
    if (g_server) return KILN_ERR_UNAVAILABLE;
    if (bad_list(files, count, row_size, sizeof(KilnOwnBonesFile))) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<std::shared_ptr<const Set>> sets;
    for (uint32_t i = 0; i < count; ++i) {
        const auto f = row_of<KilnOwnBonesFile>(files, i, row_size);
        auto set = std::make_shared<Set>();
        const char* why = "it has no number or no bytes";
        if (!bad_file(f) && Set::parse(f.bytes, f.size, *set, &why)) {
            if (set->number == f.number) {
                set->name = name_of(f);
                sets.push_back(std::move(set));
                continue;
            }
            why = "the file's own number is another one";
        }
        logf(KILN_LOG_WARN, "own bones: the bone set %.200s is refused: %s", name_of(f).c_str(), why);
        return KILN_ERR_INVALID_ARGUMENT;
    }
    return g_table.set_sets(owner, std::move(sets)) ? KILN_OK : KILN_ERR_REVOKED;
}

KilnResult KILN_CALL set_clips(KilnOwner owner, const KilnOwnBonesFile* files, uint32_t count, uint32_t row_size) {
    if (g_server) return KILN_ERR_UNAVAILABLE;
    if (bad_list(files, count, row_size, sizeof(KilnOwnBonesFile))) return KILN_ERR_INVALID_ARGUMENT;
    Clips clips;
    for (uint32_t i = 0; i < count; ++i) {
        const auto f = row_of<KilnOwnBonesFile>(files, i, row_size);
        auto clip = std::make_shared<kbc::Clip>();
        const char* why = "it has no number or no bytes";
        if (bad_file(f) || !kbc::Clip::parse(f.bytes, f.size, *clip, &why)) {
            logf(KILN_LOG_WARN, "own bones: the clip %.200s is refused: %s", name_of(f).c_str(), why);
            return KILN_ERR_INVALID_ARGUMENT;
        }
        clips[f.number] = std::move(clip);
    }
    return g_table.set_clips(owner, std::move(clips)) ? KILN_OK : KILN_ERR_REVOKED;
}

KilnResult KILN_CALL set_player_skeleton(KilnOwner, const uint16_t* parents, uint32_t count) {
    if (g_server) return KILN_ERR_UNAVAILABLE;
    return parents && g_table.set_player_parents(parents, count) ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
}

KilnResult KILN_CALL set_playing(KilnOwner owner, KilnEntity entity, const KilnOwnBonesClip* rows, uint32_t count,
                                 uint32_t row_size) {
    if (g_server) return KILN_ERR_UNAVAILABLE;
    if (!entity || bad_list(rows, count, row_size, sizeof(KilnOwnBonesClip))) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<ClipRow> list;
    for (uint32_t i = 0; i < count; ++i) {
        list.push_back(row_of<ClipRow>(rows, i, row_size));
        if (!valid(list.back())) return KILN_ERR_INVALID_ARGUMENT;
    }
    return g_table.playing(owner, entity, std::move(list)) ? KILN_OK : KILN_ERR_REVOKED;
}

KilnResult KILN_CALL set_turns(KilnOwner owner, KilnEntity entity, const KilnOwnBonesTurn* rows, uint32_t count,
                               uint32_t row_size) {
    if (g_server) return KILN_ERR_UNAVAILABLE;
    if (!entity || bad_list(rows, count, row_size, sizeof(KilnOwnBonesTurn))) return KILN_ERR_INVALID_ARGUMENT;
    std::vector<TurnRow> list;
    for (uint32_t i = 0; i < count; ++i) {
        list.push_back(row_of<TurnRow>(rows, i, row_size));
        if (!valid(list.back())) return KILN_ERR_INVALID_ARGUMENT;
    }
    return g_table.turns(owner, entity, std::move(list)) ? KILN_OK : KILN_ERR_REVOKED;
}

// g_mu held: kiln.types' layout of the transform a character is drawn at.
void resolve_transform() {
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t) return;  // loads after some services: asked again
    g_transform.tried = true;
    uint64_t at = 0, position = 0, orientation = 0, scale = 0;
    uint32_t at_size = 0, position_size = 0, orientation_size = 0, scale_size = 0;
    const uint32_t size = kiln::game_enum::type_size(t, "keen::ecs::RenderTransform");
    // kiln-game-value: kiln.types keen::WorldTransform: position 3 x int64 (32.32 metres), orientation 4 floats, scale 3
    if (!kiln::game_enum::field(t, "keen::ecs::RenderTransform", "transform", &at, &at_size) ||
        !kiln::game_enum::field(t, "keen::WorldTransform", "position", &position, &position_size) || position_size != 24 ||
        !kiln::game_enum::field(t, "keen::WorldTransform", "orientation", &orientation, &orientation_size) ||
        orientation_size != 16 || !kiln::game_enum::field(t, "keen::WorldTransform", "scale", &scale, &scale_size) ||
        scale_size != 12 || at + at_size > size || position + position_size > at_size ||
        orientation + orientation_size > at_size || scale + scale_size > at_size)
        return;
    g_transform.size = size;
    g_transform.position = static_cast<uint32_t>(at + position);
    g_transform.orientation = static_cast<uint32_t>(at + orientation);
    g_transform.scale = static_cast<uint32_t>(at + scale);
    g_transform.hash = g_world->component_hash(ks("RenderTransform"));
    g_transform.ok = g_transform.hash != 0;
}

// Where the character stands: a bone's place in the character becomes its place in the world.
KilnResult to_world(KilnEntity entity, const Drawn& bone, KilnOwnBonesDrawn* out) {
    Transform layout;
    {
        std::lock_guard lock(g_mu);
        if (!g_transform.tried) resolve_transform();
        layout = g_transform;
    }
    const uint64_t session = g_world->game_world_session(KILN_WORLD_CLIENT);
    if (!layout.ok || !session) return KILN_ERR_UNAVAILABLE;
    KilnObjectRef ref{};
    ref.size = sizeof ref;
    if (const KilnResult rc = g_world->entity_open(g_owner, g_owner, KILN_WORLD_CLIENT, session, entity, &ref); rc != KILN_OK)
        return rc;
    std::vector<uint8_t> bytes(layout.size);
    uint32_t need = 0;
    if (const KilnResult rc = g_world->ecs_snapshot(g_owner, &ref, layout.hash, bytes.data(), layout.size, &need); rc != KILN_OK)
        return rc;
    if (need != layout.size) return KILN_ERR_UNAVAILABLE;
    int64_t fixed[3];
    float turn[4], scale[3];
    std::memcpy(fixed, bytes.data() + layout.position, sizeof fixed);
    std::memcpy(turn, bytes.data() + layout.orientation, sizeof turn);
    std::memcpy(scale, bytes.data() + layout.scale, sizeof scale);
    const kbc::Quat at{turn[0], turn[1], turn[2], turn[3]};
    const kbc::Vec3 offset =
        Table::rotate(at, {bone.position[0] * scale[0], bone.position[1] * scale[1], bone.position[2] * scale[2]});
    const float metres[3] = {offset.x, offset.y, offset.z};
    for (int i = 0; i < 3; ++i) out->position[i] = static_cast<double>(fixed[i]) * (1.0 / 4294967296.0) + metres[i];
    const kbc::Quat world = kbc::normalized(kbc::mul(at, {bone.rotation[0], bone.rotation[1], bone.rotation[2], bone.rotation[3]}));
    const float rotation[4] = {world.x, world.y, world.z, world.w};
    std::memcpy(out->rotation, rotation, sizeof rotation);
    return KILN_OK;
}

KilnResult KILN_CALL drawn(KilnEntity entity, uint32_t set, uint32_t joint, KilnOwnBonesDrawn* out) {
    if (g_server) return KILN_ERR_UNAVAILABLE;
    if (!entity || !out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    Drawn bone{};
    if (!g_supported.load(std::memory_order_acquire) || !g_table.drawn(entity, set, joint, &bone)) return KILN_ERR_NOT_FOUND;
    std::memcpy(out->local_position, bone.local_position, sizeof out->local_position);
    std::memcpy(out->local_rotation, bone.local_rotation, sizeof out->local_rotation);
    std::memcpy(out->local_scale, bone.local_scale, sizeof out->local_scale);
    return to_world(entity, bone, out);
}

KilnResult KILN_CALL clear_owner(KilnOwner owner) {
    if (g_server) return KILN_ERR_UNAVAILABLE;
    g_table.retire(owner);
    return KILN_OK;
}

KilnResult KILN_CALL status(KilnOwnBonesStatus* out) {
    if (g_server) return KILN_ERR_UNAVAILABLE;
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    const Counts c = g_table.counts();
    *out = {sizeof *out, g_installed.load() ? 1u : 0u, c.sets, c.clips, c.wanted, c.poses, c.refused};
    return KILN_OK;
}

const KilnOwnBonesApi kService{{sizeof(KilnOwnBonesApi), KILN_OWN_BONES_VERSION},
                               &set_sets,
                               &set_clips,
                               &set_player_skeleton,
                               &set_playing,
                               &set_turns,
                               &drawn,
                               &clear_owner,
                               &status};

bool world_stages() {
    return g_world && g_world->header.size >= offsetof(KilnWorldApi, game_world_session) + sizeof g_world->game_world_session &&
           g_world->game_program_find && g_world->game_program_list && g_world->game_program_wrap &&
           g_world->game_program_unwrap && g_world->game_wrap_info && g_world->game_slice_iterate && g_world->game_slice_slot &&
           g_world->game_world_session && g_world->entity_open && g_world->ecs_snapshot && g_world->component_hash;
}

bool calls() {
    const auto find = [](const char* name, auto* fn) {
        uintptr_t at = 0;
        if (!g_api->symbol || g_api->symbol(ks(name), &at) != KILN_OK || !at) return false;
        *fn = reinterpret_cast<std::remove_pointer_t<decltype(fn)>>(at);
        return true;
    };
    return find("ownpose/Create", &g_calls.create) && find("ownpose/Submit", &g_calls.submit) &&
           find("ownpose/Release", &g_calls.release) && find("ownpose/GraphInstance", &g_calls.instance) &&
           find("ownpose/GraphJoints", &g_calls.joints) && find("ownpose/GraphReady", &g_calls.ready);
}

}  // namespace

uint32_t pose_for(uint32_t entity, uint32_t set) {
    if (!g_supported.load(std::memory_order_acquire) || g_fault.load(std::memory_order_acquire) || !entity) return 0;
    const uint32_t pose = g_table.pose_for(entity, set);
    if (g_installed.load(std::memory_order_acquire)) {
        // a stage kiln.world has taken out says nothing of it: looked at now and then while somebody asks
        if (g_asks.fetch_add(1, std::memory_order_relaxed) % kLookEvery == kLookEvery - 1) post_sync();
    } else if (!g_table.idle()) {
        post_sync();
    }
    return pose;
}

bool own_poses(uint32_t entity, OwnPoseRef* out, uint32_t capacity, uint32_t* count) {
    return g_table.own_poses(entity, out, capacity, count);
}

void init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
}

KilnResult pose_register(const KilnApi* api, KilnOwner owner) {
    return api->register_service(owner, KilnStr{KILN_OWN_BONES_SERVICE, sizeof(KILN_OWN_BONES_SERVICE) - 1}, &kService);
}

void ready(const KilnCapsApi* caps, const KilnWorldApi* world) {
    g_caps = caps;
    g_world = world;
    g_server = g_api->size >= offsetof(KilnApi, side) + sizeof g_api->side && g_api->side && g_api->side() == KILN_SIDE_SERVER;
    if (g_server)
        return report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "bones are posed by players' games");
    if (kiln_caps_held(caps, ks(kCap)))
        return report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, "held by the client gate");
    if (!g_api->feature || !g_api->feature(ks("visuals.own_bones")) || !calls())
        return report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, "this game build's pose calls aren't verified");
    if (!world_stages())
        return report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SERVICE_MISSING, "need kiln.world's stages on the game's programs");
    g_supported.store(true, std::memory_order_release);
    report(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "a character's extra pose is made once it wears a part on a mod's bones");
}

void retire(KilnOwner owner) { g_table.retire(owner); }

void unload() {
    std::lock_guard lock(g_mu);
    g_supported.store(false, std::memory_order_release);
    remove_stage();
    // the handles are left to the render scene: nothing of ours runs in the program any more to release them there
    g_table.forget_all();
}

}  // namespace kop
