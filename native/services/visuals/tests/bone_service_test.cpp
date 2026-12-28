// SPDX-License-Identifier: MIT
// The two bone services of kiln.visuals as they ship (own_pose.cpp and bone_layer.cpp) in one made-up client: its actors,
// graph instances, pose store and matrices are laid out as sigdb and the game's own types have them for the newest client
// build (bone_game.inc, made by bone_service_test.sh). A step runs in the game's order: the client's Pre, the parts' stage
// asking for poses, the graph program, the animation jobs (the tap), the pose program, the matrices (the link).
// One scenario per process (argv[1]): both services keep their state for the life of the process.
// "bench" prints what a step costs with 40 characters in view (built with -O2, without sanitizers).
#undef NDEBUG
#include <algorithm>
#include <atomic>
#include <cassert>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

#include "bone_layer.h"
#include "bone_run.h"
#include "bone_test_skeleton.h"
#include "body_places.h"
#include "preview_parts.h"
#include "game_functions/combat.g.h"
#include "game_functions/preview.g.h"
#include "own_pose.h"
#include "own_pose_service.h"
#include "seh.h"
#include "services/kiln_bone_layer.h"
#include "services/kiln_caps.h"
#include "services/kiln_character_editor.h"
#include "services/kiln_gate_functions.h"
#include "services/kiln_hooks.h"
#include "services/kiln_own_bones.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"

// The drawing stage has its own renderer tests. Count accepted poses here while both preview services run.
namespace kpl {
int draws = 0;
bool places_drawn() { return true; }
std::shared_ptr<const PreviewItems> preview_items(const void* registry, uint32_t list, uint32_t) {
    assert(registry && list == 12);
    return {};
}
bool preview_worn(uint32_t list) { return list == 12; }
uint64_t preview_sequence(uint32_t list) { return list; }
bool preview_model(const void*, uint32_t, uint32_t, uint8_t[16]) { return false; }
bool preview_step(const PreviewFigure& f, kpp::Loads&, PreviewMasks* out) {
    assert(f.list == 12 && f.pose && f.scene);
    assert(!f.items);  // the item registry belonged to the producer, not Update
    ++draws;
    *out = {};
    return true;
}
bool preview_drop(const void*, kpp::Loads&, bool) { return true; }
uint32_t preview_gradient(const void*, uint32_t) { return 0; }
}  // namespace kpl

namespace {

using PoseTap = kiln::gate::functions::combat::graphEval::tap_poseReady;
constexpr KilnOwner kSelf = 7, kMod = 100, kOther = 101, kThird = 102;
constexpr uint32_t kJ = kbl::kJoints;
constexpr float kPi = 3.14159265f;

// ---- the newest client build: constants, and the types the services ask for ----
struct Type {
    const char* name;
    uint8_t kind;
    uint32_t size;
    struct Member {
        const char* name;
        int64_t at;
        uint32_t size;
    };
    std::vector<Member> members;  // a struct's fields (offset, size of their type), an enum's names (value)
};
const std::vector<Type>& types() {
    static const std::vector<Type> all = {
#define KILN_TYPES
#include "bone_game.inc"
#undef KILN_TYPES
    };
    return all;
}
const std::map<std::string, int64_t> kConstants = {
#define KILN_CONSTANTS
#include "bone_game.inc"
#undef KILN_CONSTANTS
};
uint32_t at_of(const char* name) { return static_cast<uint32_t>(kConstants.at(name)); }
const Type& type(const std::string& name) {
    for (const Type& t : types())
        if (name == t.name) return t;
    std::fprintf(stderr, "no type %s\n", name.c_str());
    std::abort();
}
int64_t member(const std::string& of, const std::string& name) {
    for (const auto& m : type(of).members)
        if (name == m.name) return m.at;
    std::fprintf(stderr, "no %s in %s\n", name.c_str(), of.c_str());
    std::abort();
}
uint64_t state(const char* flag) { return uint64_t{1} << member("keen::actor::StateFlag", flag); }
uint32_t hash_of(std::string_view s) {
    uint32_t h = 2166136261u;
    for (char c : s) h = (h ^ static_cast<uint8_t>(c)) * 16777619u;
    return h;
}

template <class T>
void put(void* at, T v) {
    std::memcpy(at, &v, sizeof v);
}
template <class T>
T get(const void* at) {
    T v;
    std::memcpy(&v, at, sizeof v);
    return v;
}
KilnStr str(const char* s) { return {s, std::strlen(s)}; }
std::string text(KilnStr s) { return s.ptr ? std::string(s.ptr, s.len) : std::string(); }

// ---- the game ----
std::string g_faults_in;  // the game call that faults
int g_faulted = 0;
void maybe_fault(const char* call) {
    if (g_faults_in == call) ++g_faulted, throw 1;
}
std::chrono::microseconds g_submit_takes{0}, g_instance_takes{0};
void work(std::chrono::microseconds t) {
    if (t.count() == 0) return;
    for (const auto until = kbr::Clock::now() + t; kbr::Clock::now() < until;) {}
}

struct Actor {
    uint32_t id = 0, graph = 0, pose = 0;
    std::map<uint32_t, std::vector<uint8_t>> components;
    std::vector<uint8_t> instance = std::vector<uint8_t>(0x1000);
    skel::Body game;                                             // what the graph makes of it this step
    std::vector<float> finished = std::vector<float>(kJ * 12);  // the instance's finished joints
    int evaluated = 0;
    std::vector<uint8_t>& component(const char* name) {
        auto& c = components[hash_of(name)];
        if (c.empty()) c.resize(type(std::string("keen::ecs::") + name).size);
        return c;
    }
};

struct Pose {
    uint32_t handle = 0, joints = 0, submits = 0;
    std::vector<uint16_t> parents;
    std::vector<uint8_t> hierarchy;
};

struct Game {
    static constexpr uint32_t kSlots = 4096, kEach = 256;
    std::vector<std::unique_ptr<Actor>> actors;
    std::vector<uint8_t> scene = std::vector<uint8_t>(0x1000), store = std::vector<uint8_t>(0x1000), shards = std::vector<uint8_t>(64),
                         entries, system = std::vector<uint8_t>(64);
    std::vector<float> locals, matrices;
    std::map<uint32_t, Pose> poses;                  // by handle
    std::map<uint8_t, std::vector<uint16_t>> skeletons;  // a mod's, by its first byte: the parents of its own bones
    uint32_t next = 1, creates = 0, releases = 0, wrong = 0;
    bool refuse = false;
    std::vector<uint16_t> parents;
    std::vector<uint8_t> player_hierarchy;

    Game() : entries(size_t{kSlots} * at_of("anim/scene.entry_stride")) {
        const skel::Body b;
        parents.assign(b.parents, b.parents + kJ);
        player_hierarchy = hierarchy(parents);
        put(scene.data() + at_of("anim/render_scene.poses"), store.data());
        put<uint64_t>(store.data() + at_of("anim/scene.shard_shift"), 12);
        put<uint64_t>(store.data() + at_of("anim/scene.slot_mask"), kSlots - 1);
        put<uint64_t>(store.data() + at_of("anim/scene.shard_count"), 1);
        put(store.data() + at_of("anim/scene.shards"), shards.data());
        put(shards.data() + at_of("anim/scene.shard_entries"), entries.data());
        put<uint64_t>(shards.data() + at_of("anim/scene.shard_slots"), kSlots);
        room(64);
    }
    static std::vector<uint8_t> hierarchy(const std::vector<uint16_t>& parents) {
        std::vector<uint8_t> h(64 + parents.size() * 2);
        put<uint32_t>(h.data() + at_of("anim/hierarchy.count"), static_cast<uint32_t>(parents.size()));
        put<int32_t>(h.data() + at_of("anim/hierarchy.parents"), 64 - static_cast<int32_t>(at_of("anim/hierarchy.parents")));
        std::memcpy(h.data() + 64, parents.data(), parents.size() * 2);
        return h;
    }
    void room(uint32_t slots) {  // before the first step only: the services keep addresses in it
        locals.assign(size_t{slots} * kEach * 12, 0), matrices.assign(size_t{slots} * kEach * 16, 0);
        put(store.data() + at_of("anim/scene.locals"), locals.data());
        put(store.data() + at_of("anim/scene.matrices"), matrices.data());
    }
    uint32_t make(const std::vector<uint16_t>& own) {
        const uint32_t slot = next++;
        assert(size_t{slot} * kEach * 12 < locals.size());
        const uint32_t handle = 3u << 16 | slot;
        uint8_t* e = entries.data() + size_t{slot} * at_of("anim/scene.entry_stride");
        put<uint32_t>(e, 3);
        uint8_t* p = e + at_of("anim/scene.entry_pose");
        Pose& pose = poses[handle];
        pose.handle = handle, pose.joints = kJ + static_cast<uint32_t>(own.size());
        pose.parents = parents;
        pose.parents.insert(pose.parents.end(), own.begin(), own.end());
        pose.hierarchy = hierarchy(pose.parents);
        put<uint32_t>(p + at_of("anim/pose.start"), slot * kEach);
        put<uint32_t>(p + at_of("anim/pose.count"), pose.joints);
        return handle;
    }
    float* locals_of(uint32_t handle) { return locals.data() + size_t{handle & 0xffff} * kEach * 12; }
    float* matrices_of(uint32_t handle) { return matrices.data() + size_t{handle & 0xffff} * kEach * 16; }

    Actor& add(uint32_t id) {
        actors.push_back(std::make_unique<Actor>());
        Actor& a = *actors.back();
        a.id = id, a.graph = static_cast<uint32_t>(actors.size()), a.pose = make({});
        a.instance[at_of("anim/instance.two_pass")] = 1;  // the player's graph has a post-process pass (21319e83)
        auto& graph = a.component("AnimationGraphComponent2");
        put(graph.data() + member("keen::ecs::AnimationGraphComponent2", "animationGraphHandle"), a.graph);
        put(graph.data() + member("keen::ecs::AnimationGraphComponent2", "renderPoseHandle"), a.pose);
        auto& at = a.component("RenderTransform");
        put<int64_t>(at.data() + member("keen::WorldTransform", "position"), int64_t{1000} << 32);
        put(at.data() + member("keen::WorldTransform", "orientation") + 12, 1.f);
        for (int i = 0; i < 3; ++i) put(at.data() + member("keen::WorldTransform", "scale") + i * 4, 1.f);
        (void)a.component("ClientActor");
        return a;
    }
    Actor* find(uint32_t id) {
        for (auto& a : actors)
            if (a->id == id) return a.get();
        return nullptr;
    }
};
Game* g_game = nullptr;

uint8_t* graph_instance(void* system, uint32_t handle) {
    work(g_instance_takes);
    maybe_fault("instance");
    if (system != g_game->system.data() || !handle || handle > g_game->actors.size()) return nullptr;
    return g_game->actors[handle - 1]->instance.data();
}
struct Span {
    const void* data;
    uint64_t count;
};
Actor& of_instance(void* instance) {
    for (auto& a : g_game->actors)
        if (a->instance.data() == instance) return *a;
    std::abort();
}
Span* graph_joints(Span* out, void* instance) {
    maybe_fault("joints");
    return *out = {of_instance(instance).finished.data(), kJ}, out;
}
uint8_t graph_ready(void* instance) { return of_instance(instance).evaluated != 0; }
uint32_t pose_create(void* scene, const uint8_t* skeleton, const uint8_t*) {
    maybe_fault("create");
    assert(scene == g_game->scene.data());
    ++g_game->creates;
    if (g_game->refuse || !g_game->skeletons.count(skeleton[0])) return 0;
    return g_game->make(g_game->skeletons.at(skeleton[0]));
}
void pose_submit(void*, uint32_t pose, const Span* joints) {
    work(g_submit_takes);
    maybe_fault("submit");
    const auto p = g_game->poses.find(pose);
    if (p == g_game->poses.end() || p->second.joints != joints->count) {
        ++g_game->wrong;
        return;
    }
    ++p->second.submits;
    std::memcpy(g_game->locals_of(pose), joints->data, joints->count * 48);
}
void pose_release(void*, uint32_t pose) {
    maybe_fault("release");
    ++g_game->releases;
    if (!g_game->poses.erase(pose)) ++g_game->wrong;
    else put<uint32_t>(g_game->entries.data() + size_t{pose & 0xffff} * at_of("anim/scene.entry_stride"), 0);
}
void pose_matrices(void* out_span, void* in_span, const void* hierarchy) {
    const auto* h = static_cast<const uint8_t*>(hierarchy);
    const uint32_t n = get<uint32_t>(h + at_of("anim/hierarchy.count"));
    const float* in = *static_cast<float**>(in_span);
    float* out = *static_cast<float**>(out_span);
    for (uint32_t j = 0; j < n; ++j) {
        const float* l = in + size_t{j} * 12;
        const kbc::Quat q{l[0], l[1], l[2], l[3]};
        float m[16] = {};
        for (int r = 0; r < 3; ++r) {
            const kbc::Vec3 axis = kbl::rotate(q, {r == 0 ? l[8] : 0.f, r == 1 ? l[9] : 0.f, r == 2 ? l[10] : 0.f});
            m[r * 4] = axis.x, m[r * 4 + 1] = axis.y, m[r * 4 + 2] = axis.z;
        }
        m[12] = l[4], m[13] = l[5], m[14] = l[6], m[15] = 1;
        const uint16_t up = get<uint16_t>(h + 64 + j * 2);
        float* to = out + size_t{j} * 16;
        if (up >= j) {
            std::memcpy(to, m, sizeof m);
            continue;
        }
        const float* p = out + size_t{up} * 16;
        for (int r = 0; r < 4; ++r)
            for (int c = 0; c < 4; ++c) to[r * 4 + c] = m[r * 4] * p[c] + m[r * 4 + 1] * p[4 + c] + m[r * 4 + 2] * p[8 + c] + m[r * 4 + 3] * p[12 + c];
    }
}

// ---- the core ----
struct Wrap {
    KilnHandle handle;
    int32_t program;
    KilnWrapStageFn fn;
    void* user;
};
struct Tap {
    KilnHandle handle;
    KilnGameTapFn fn;
    void* user;
    KilnGameFuncDestroyFn destroy;
};
constexpr const char* kPrograms[] = {"client_update_animation_graph_2", "update_animation_graph_pose_2"};
constexpr int32_t kGraph = 0, kPose = 1;
std::atomic<KilnHandle> g_next{1};
std::vector<Wrap> g_wraps;
std::vector<Tap> g_taps;
std::recursive_mutex g_gate_mu;  // the lists of taps and subscriptions, and whoever runs them
// Before and after the update of a character preview (KILN_GF_PHASE_*).
struct Sub {
    KilnHandle handle;
    uint32_t id;
    uint32_t phase;
    KilnGameFuncFn fn;
    void* user;
    KilnGameFuncDestroyFn destroy;
};
std::vector<Sub> g_subs;
KilnCharacterEditorApi g_editor{};
KilnCharEditorState g_editor_state{};
constexpr uintptr_t kLocal = 0x1100, kBarber = 0x1200, kSelection = 0x1300, kJournal = 0x1400;
// The links after anim/PoseMatrices, each in a place of its own that calls on to the ones below it.
using MatricesFn = void (*)(void*, void*, const void*);
std::atomic<MatricesFn> g_chain[2];
KilnHandle g_link_at[2];
KilnHandle g_link = 0;  // any of them
template <int kBelow>
void run_links(void* out, void* in, const void* hierarchy) {
    for (int i = kBelow - 1; i >= 0; --i)
        if (const MatricesFn fn = g_chain[i].load()) return fn(out, in, hierarchy);
    pose_matrices(out, in, hierarchy);
}
KilnTickFn g_pre = nullptr;
std::vector<std::pair<KilnTaskFn, void*>> g_posted;
std::mutex g_posted_mu;
std::mutex g_log_mu;
std::vector<std::string> g_log;  // warnings and infos
std::map<std::string, uint32_t> g_rows;
std::string g_stage_stopped;  // kiln.world took the stages out, and why
std::atomic<uint64_t> g_calls{0};  // of the core and of kiln.world, by the services
uint64_t g_step = 0;
int g_threads = 1;  // the slices of the graph program, each on a thread of its own
const KilnBoneLayerApi* g_layer = nullptr;
const KilnOwnBonesApi* g_own = nullptr;

KilnApi g_api{};
KilnWorldApi g_world{};
KilnCapsApi g_caps{};
KilnHooksApi g_hooks{};
KilnGateFunctionsApi g_gate{};
KilnTypesApi g_types{};

struct Slice {
    std::vector<std::array<uint32_t, 4>> ids;
    int32_t program;
};
const std::vector<const char*>& declared(int32_t program, int32_t list) {
    static const std::vector<const char*> none, graph = {"CharacterState", "AnimationGraphComponent2"}, transform = {"RenderTransform"},
                                                system = {"AnimationGraphSystem"}, scene = {"RenderScene"};
    if (list == KILN_GAME_LIST_WRITE) return graph;
    if (program == kGraph) return list == KILN_GAME_LIST_READ ? transform : list == KILN_GAME_LIST_SYS_WRITE ? system : none;
    return list == KILN_GAME_LIST_SYS_WRITE ? scene : list == KILN_GAME_LIST_SYS_READ ? system : none;
}

void fake_core() {
    g_world.header = {sizeof g_world, KILN_WORLD_VERSION};
    g_world.game_world_session = [](uint32_t) { return uint64_t{5}; };
    g_world.component_hash = [](KilnStr name) { return hash_of(text(name)); };
    g_world.entity_open = [](KilnOwner, uint64_t, uint32_t, uint64_t, KilnEntity e, KilnObjectRef* ref) -> KilnResult {
        ++g_calls;
        return g_game->find(e) ? (ref->entity = e, KILN_OK) : KILN_ERR_NOT_FOUND;
    };
    g_world.ecs_snapshot = [](KilnOwner, const KilnObjectRef* ref, uint32_t component, void* out, uint32_t room,
                              uint32_t* need) -> KilnResult {
        ++g_calls;
        const Actor* a = g_game->find(static_cast<uint32_t>(ref->entity));
        if (!a || !a->components.count(component)) return KILN_ERR_NOT_FOUND;
        const auto& c = a->components.at(component);
        *need = static_cast<uint32_t>(c.size());
        if (room < c.size()) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(out, c.data(), c.size());
        return KILN_OK;
    };
    g_world.game_program_find = [](uint32_t, KilnStr name) -> int32_t {
        for (int32_t i = 0; i < 2; ++i)
            if (text(name) == kPrograms[i]) return i;
        return -1;
    };
    g_world.game_program_list = [](uint32_t, int32_t program, int32_t list, KilnStr* names, uint32_t room) -> int32_t {
        const auto& all = declared(program, list);
        for (uint32_t i = 0; i < all.size() && i < room; ++i) names[i] = str(all[i]);
        return static_cast<int32_t>(all.size());
    };
    g_world.game_program_wrap = [](KilnOwner, uint32_t, int32_t program, int32_t, int32_t, KilnWrapStageFn fn, void* user,
                                   KilnHandle* out) -> KilnResult {
        g_wraps.push_back({g_next, program, fn, user});
        return *out = g_next++, KILN_OK;
    };
    g_world.game_program_unwrap = [](KilnHandle h) -> KilnResult {
        return std::erase_if(g_wraps, [&](const Wrap& w) { return w.handle == h; }) ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
    g_world.game_wrap_info = [](KilnHandle, KilnGameWrapInfo* out) -> KilnResult {
        out->state = KILN_WRAP_ACTIVE;
        out->disabled = g_stage_stopped.empty() ? KILN_WRAP_OK : KILN_WRAP_BUDGET;
        std::snprintf(out->detail, sizeof out->detail, "%s", g_stage_stopped.c_str());
        return KILN_OK;
    };
    g_world.game_slice_iterate = [](KilnGameSlice* s, KilnSliceEntityFn each, void* user) -> KilnResult {
        const auto& slice = *static_cast<Slice*>(s->internal);
        for (uint32_t row = 0; row < s->count; ++row) {
            uint64_t iter = row;
            if (each(&iter, row, slice.ids[row][0], user)) break;
        }
        return KILN_OK;
    };
    g_world.game_slice_slot = [](KilnGameSlice* s, const uint64_t* iter, int32_t list, int32_t i, uint32_t* size,
                                 uint8_t* writable) -> void* {
        const auto& slice = *static_cast<Slice*>(s->internal);
        const char* name = declared(slice.program, list).at(static_cast<size_t>(i));
        if (writable) *writable = 1;
        if (name == std::string_view("RenderScene")) return g_game->scene.data();
        if (name == std::string_view("AnimationGraphSystem")) return g_game->system.data();
        auto& c = g_game->find(slice.ids.at(*iter)[0])->components.at(hash_of(name));
        if (size) *size = static_cast<uint32_t>(c.size());
        return c.data();
    };

    g_caps.header = {sizeof g_caps, KILN_CAPS_VERSION};
    g_caps.report = [](KilnOwner, KilnStr name, uint32_t state, uint32_t, KilnStr) -> KilnResult { return g_rows[text(name)] = state, KILN_OK; };
    g_caps.find = [](KilnStr, KilnCapRow*) -> KilnResult { return KILN_ERR_NOT_FOUND; };

    g_hooks.header = {sizeof g_hooks, KILN_HOOKS_VERSION};
    g_hooks.raw_detour = [](KilnOwner, uintptr_t target, const KilnHookOrder*, void* fn, void** original, KilnHandle* out) -> KilnResult {
        assert(target == reinterpret_cast<uintptr_t>(&pose_matrices));
        static constexpr MatricesFn kNext[] = {&run_links<0>, &run_links<1>};
        const int at = g_chain[0].load() ? 1 : 0;
        assert(!g_chain[at].load());
        *original = reinterpret_cast<void*>(kNext[at]);
        g_link = g_link_at[at] = *out = g_next++;
        g_chain[at] = reinterpret_cast<MatricesFn>(fn);
        return KILN_OK;
    };
    g_hooks.revoke = [](KilnHandle h) -> KilnResult {
        for (int i = 0; i < 2; ++i)
            if (h && h == g_link_at[i]) {
                g_chain[i] = nullptr, g_link_at[i] = 0;
                return g_link = g_link_at[1 - i], KILN_OK;
            }
        return KILN_ERR_NOT_FOUND;
    };

    g_gate.header = {sizeof g_gate, KILN_GATE_FUNCTIONS_VERSION};
    g_gate.tap_state = [](uint32_t, uint32_t) -> uint32_t { return KILN_GF_STATE_RESOLVED; };
    g_gate.state = [](uint32_t) -> uint32_t { return KILN_GF_STATE_RESOLVED; };
    g_gate.subscribe = [](KilnOwner, const KilnGameFuncSubDesc* d, KilnGameFuncFn fn, void* user, KilnHandle* out) -> KilnResult {
        assert(d->func_id == kiln::gate::functions::preview::update::kStableId ||
               d->func_id == kiln::gate::functions::preview::appearancePrefix::kStableId);
        std::lock_guard lock(g_gate_mu);
        *out = g_next++;
        g_subs.push_back({*out, d->func_id, d->phase, fn, user, d->destroy_user});
        return KILN_OK;
    };
    g_gate.subscribe_tap = [](KilnOwner, const KilnGameFuncTapDesc* d, KilnGameTapFn fn, void* user, KilnHandle* out) -> KilnResult {
        assert(d->tap_index == PoseTap::kTapIndex);
        std::lock_guard lock(g_gate_mu);
        *out = g_next++;
        g_taps.push_back({*out, fn, user, d->destroy_user});
        return KILN_OK;
    };
    g_gate.unsubscribe = [](KilnHandle h) -> KilnResult {
        std::lock_guard lock(g_gate_mu);  // the core too returns only once no handler of it runs
        for (auto it = g_subs.begin(); it != g_subs.end(); ++it)
            if (it->handle == h) {
                if (it->destroy) it->destroy(it->user);
                g_subs.erase(it);
                return KILN_OK;
            }
        for (auto it = g_taps.begin(); it != g_taps.end(); ++it)
            if (it->handle == h) {
                if (it->destroy) it->destroy(it->user);
                g_taps.erase(it);
                return KILN_OK;
            }
        return KILN_ERR_NOT_FOUND;
    };
    kiln::gate::functions::bind(&g_gate);

    g_types.header = {sizeof g_types, KILN_TYPES_VERSION};
    g_types.type_by_name = [](KilnStr name) -> const KilnType* {
        for (const Type& t : types())
            if (text(name) == t.name) return reinterpret_cast<const KilnType*>(&t);
        return nullptr;
    };
    g_types.type_info = [](const KilnType* type, KilnTypeInfo* out) -> KilnResult {
        const Type& t = *reinterpret_cast<const Type*>(type);
        out->kind = t.kind, out->type_size = t.size, out->field_count = static_cast<uint32_t>(t.members.size());
        return KILN_OK;
    };
    g_types.type_field = [](const KilnType* type, uint32_t i, KilnTypeField* out) -> KilnResult {
        static std::map<uint32_t, Type> sized;  // a field's type: only its size is asked for
        const auto& m = reinterpret_cast<const Type*>(type)->members.at(i);
        const Type& t = sized.try_emplace(m.size, Type{"", KILN_TYPE_STRUCT, m.size, {}}).first->second;
        *out = {str(m.name), reinterpret_cast<const KilnType*>(&t), static_cast<uint64_t>(m.at)};
        return KILN_OK;
    };
    g_types.type_enum = [](const KilnType* type, uint32_t i, KilnStr* name, int64_t* value) -> KilnResult {
        const auto& m = reinterpret_cast<const Type*>(type)->members.at(i);
        return *name = str(m.name), *value = m.at, KILN_OK;
    };

    g_api.size = sizeof g_api;
    g_api.abi_version = KILN_ABI_VERSION;
    g_api.side = [] { return uint32_t{KILN_SIDE_CLIENT}; };
    g_api.log = [](KilnOwner, int32_t, KilnStr line) {
        std::lock_guard lock(g_log_mu);
        g_log.push_back(text(line));
    };
    g_api.feature = [](KilnStr) { return true; };
    g_api.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const auto c = kConstants.find(text(name));
        return c == kConstants.end() ? KILN_ERR_NOT_FOUND : (*out = c->second, KILN_OK);
    };
    g_api.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        static const std::map<std::string, uintptr_t> all = {
            {"preview/LocalAppearancePrefixRet", kLocal},
            {"ui/BarberAppearancePrefixRet", kBarber},
            {"ui/CharSelAppearancePrefixRet", kSelection},
            {"anim/GraphInstance", reinterpret_cast<uintptr_t>(&graph_instance)},
            {"anim/PoseMatrices", reinterpret_cast<uintptr_t>(&pose_matrices)},
            {"ownpose/GraphInstance", reinterpret_cast<uintptr_t>(&graph_instance)},
            {"ownpose/GraphJoints", reinterpret_cast<uintptr_t>(&graph_joints)},
            {"ownpose/GraphReady", reinterpret_cast<uintptr_t>(&graph_ready)},
            {"ownpose/Create", reinterpret_cast<uintptr_t>(&pose_create)},
            {"ownpose/Submit", reinterpret_cast<uintptr_t>(&pose_submit)},
            {"ownpose/Release", reinterpret_cast<uintptr_t>(&pose_release)}};
        const auto s = all.find(text(name));
        return s == all.end() ? KILN_ERR_NOT_FOUND : (*out = s->second, KILN_OK);
    };
    g_editor.header = {sizeof g_editor, KILN_CHARACTER_EDITOR_VERSION};
    g_editor.state = [](KilnCharEditorState* s) -> KilnResult { *s = g_editor_state; return KILN_OK; };
    g_api.service = [](KilnStr name, uint32_t) -> const void* {
        const std::string n = text(name);
        if (n == KILN_CHARACTER_EDITOR_SERVICE) return &g_editor;
        return n == KILN_HOOKS_SERVICE ? static_cast<const void*>(&g_hooks) : n == KILN_TYPES_SERVICE ? &g_types : nullptr;
    };
    g_api.register_service = [](KilnOwner, KilnStr name, const void* table) -> KilnResult {
        if (text(name) == KILN_BONE_LAYER_SERVICE) g_layer = static_cast<const KilnBoneLayerApi*>(table);
        else g_own = static_cast<const KilnOwnBonesApi*>(table);
        return KILN_OK;
    };
    g_api.subscribe_world_tick = [](KilnOwner, uint32_t, int32_t, KilnTickFn fn, void*, KilnHandle* out) -> KilnResult {
        return g_pre = fn, *out = g_next++, KILN_OK;
    };
    g_api.unsubscribe = [](KilnHandle) -> KilnResult { return g_pre = nullptr, KILN_OK; };
    g_api.post_world = [](KilnOwner, uint32_t, KilnTaskFn fn, void* user) -> KilnResult {
        std::lock_guard lock(g_posted_mu);
        return ++g_calls, g_posted.push_back({fn, user}), KILN_OK;
    };
}

void run_program(int32_t program, int threads) {
    const auto wraps = g_wraps;
    std::vector<Slice> slices(static_cast<size_t>(threads));
    for (size_t i = 0; i < g_game->actors.size(); ++i) slices[i % slices.size()].ids.push_back({g_game->actors[i]->id, 0, 0, 0});
    const auto run = [&](Slice& s) {
        s.program = program;
        KilnGameSlice slice{};
        slice.size = sizeof slice;
        slice.world_kind = KILN_WORLD_CLIENT;
        slice.count = static_cast<uint32_t>(s.ids.size());
        slice.thread_is_world = threads == 1;
        slice.entity_ids = s.ids.empty() ? nullptr : s.ids[0].data();
        slice.entity_stride = 16;
        slice.step = g_step;
        slice.internal = &s;
        for (const Wrap& w : wraps)
            if (w.program == program && slice.count) w.fn(&slice, w.user);
    };
    if (threads == 1) return run(slices[0]);
    std::vector<std::thread> workers;
    for (Slice& s : slices) workers.emplace_back([&] { run(s); });
    for (auto& t : workers) t.join();
}

// Fault hooks for evaluate() scenarios testing cannot-draw warnings.
uint32_t g_eval_stride = (kJ + 3u) & ~3u;  // real game: ModelPose.alignedJointCount == 104 for the 102-joint player skeleton
uint64_t g_eval_depth = 1;
bool g_eval_skip_pass1 = false, g_eval_skip_tap = false;

// One pass of the animation job (0x94e3a0 -> 0x935870 -> 0x92b2c0): a pose nothing changed for is not evaluated again.
// The pose stack strides turns, places and sizes by alignedJointCount (104), while export copies kJ (102) joints.
void evaluate_pass(Actor& a, uint8_t pass, bool changed, bool from_finished) {
    const uint32_t force = at_of("anim/instance.force");
    if (!changed && !a.instance[force] && a.evaluated) return;
    a.instance[force] = 0;
    ++a.evaluated;
    const uint32_t stride = g_eval_stride;
    const size_t each = size_t{stride} * 16, frame = 3 * each + 16;
    constexpr float kPad = -77.25f;
    std::vector<float> top(frame / sizeof(float), kPad);
    auto* bytes = reinterpret_cast<uint8_t*>(top.data());
    if (from_finished) {
        for (uint32_t j = 0; j < kJ; ++j)
            for (int part = 0; part < 3; ++part) std::memcpy(bytes + part * each + j * 16, &a.finished[j * 12 + part * 4], 16);
    } else {
        skel::Body b = a.game;
        std::memcpy(bytes, b.turns, sizeof b.turns);
        std::memcpy(bytes + each, b.places, sizeof b.places);
        std::memcpy(bytes + 2 * each, b.sizes, sizeof b.sizes);
    }
    alignas(8) uint8_t stack[128] = {};
    put<const uint8_t*>(stack, g_game->player_hierarchy.data());
    put(stack + at_of("anim/stack.buffer"), bytes);
    put<uint64_t>(stack + at_of("anim/stack.buffer") + sizeof(void*), frame);
    put<uint64_t>(stack + at_of("anim/stack.frame"), frame);
    put<uint64_t>(stack + at_of("anim/stack.depth"), g_eval_depth);
    put<uint64_t>(stack + at_of("anim/stack.joints"), stride);
    KilnRegisters regs{};
    regs.rdi = reinterpret_cast<uintptr_t>(a.instance.data()), regs.rcx = reinterpret_cast<uintptr_t>(stack), regs.r15 = pass;
    if (!g_eval_skip_tap) {
        std::lock_guard lock(g_gate_mu);
        for (const Tap& t : g_taps) t.fn(&regs, 0, t.user);
    }
    for (uint32_t part = 0; part < 3; ++part)
        for (uint32_t j = kJ; j < stride; ++j)
            for (uint32_t k = 0; k < 4; ++k) assert(top[(part * stride + j) * 4 + k] == kPad);
    for (uint32_t j = 0; j < kJ; ++j)
        for (int part = 0; part < 3; ++part) std::memcpy(&a.finished[j * 12 + part * 4], bytes + part * each + j * 16, 16);
}

void evaluate(Actor& a, bool changed) {
    evaluate_pass(a, 0, changed, false);
    if (a.instance[at_of("anim/instance.two_pass")] && !g_eval_skip_pass1) evaluate_pass(a, 1, changed, true);
}

std::vector<std::pair<uint32_t, uint32_t>> g_parts;  // what the parts' stage asks a pose for: character, set
bool g_moving = true;                                // the game's own animation changes every pose

void step() {
    ++g_step;
    decltype(g_posted) posted;
    {
        std::lock_guard lock(g_posted_mu);
        posted.swap(g_posted);
    }
    for (const auto& [fn, user] : posted) fn(user);
    KilnTickInfo tick{};
    tick.size = sizeof tick, tick.world_kind = KILN_WORLD_CLIENT, tick.step = g_step;
    if (g_pre) g_pre(&tick, nullptr);
    for (const auto& [entity, set] : g_parts) (void)kop::pose_for(entity, set);
    run_program(kGraph, g_threads);
    if (g_threads == 1) {
        for (auto& a : g_game->actors) evaluate(*a, g_moving);
    } else {
        std::vector<std::thread> jobs;
        for (int t = 0; t < g_threads; ++t)
            jobs.emplace_back([t] {
                for (size_t i = static_cast<size_t>(t); i < g_game->actors.size(); i += static_cast<size_t>(g_threads)) evaluate(*g_game->actors[i], g_moving);
            });
        for (auto& j : jobs) j.join();
    }
    for (auto& a : g_game->actors) std::memcpy(g_game->locals_of(a->pose), a->finished.data(), kJ * 48);
    run_program(kPose, 1);
    for (auto& [handle, p] : g_game->poses) {
        Span out{g_game->matrices_of(handle), p.joints}, in{g_game->locals_of(handle), p.joints};
        run_links<2>(&out, &in, p.hierarchy.data());
    }
}
// The game's own character preview and one update of it (client 0x2464a0): the figure's graph, its joints into its pose, the
// matrices; all on the thread that calls.
struct Preview {
    Actor figure;
    std::vector<uint8_t> object = std::vector<uint8_t>(0x1000), options = std::vector<uint8_t>(0x1000);
    explicit Preview(bool two_pass) {
        figure.pose = g_game->make({});
        figure.instance[at_of("anim/instance.two_pass")] = two_pass;
        put(object.data() + at_of("preview/figure.scene"), g_game->scene.data());
        put(object.data() + at_of("preview/figure.graph"), figure.instance.data());
        put(object.data() + at_of("preview/figure.pose"), figure.pose);
        options[at_of("preview/options.valid")] = 1;
    }
    const float* matrices() const { return g_game->matrices_of(figure.pose); }
    float height_of(uint32_t joint) const { return matrices()[joint * 16 + 13]; }
};
constexpr uintptr_t kFromTheGame = 0x1800, kFromKiln = 0x9000;
void around(Preview& p, uint32_t phase, uintptr_t caller) {
    std::lock_guard lock(g_gate_mu);
    KilnCallFrame frame{};
    frame.gpr[0] = reinterpret_cast<uintptr_t>(p.object.data()), frame.gpr[1] = reinterpret_cast<uintptr_t>(p.options.data());
    KilnGameFuncCall call{};
    call.size = sizeof call, call.func_id = kiln::gate::functions::preview::update::kStableId, call.frame = &frame, call.caller = caller;
    for (const Sub& s : g_subs)
        if (s.id == call.func_id && s.phase == phase) s.fn(&call, s.user);
}
void produce(Preview& p, uintptr_t source, uint16_t slot = 0) {
    std::lock_guard lock(g_gate_mu);
    std::vector<uint8_t> entry(0x1000);
    put(entry.data() + at_of("ui/selection_preview.slot"), slot);
    auto* records = entry.data() + at_of("ui/selection_preview.records");
    KilnCallFrame frame{};
    uint64_t stack[2]{};
    frame.stack = stack;
    frame.gpr[0] = reinterpret_cast<uintptr_t>(records);
    // One empty preset. As in the client, the registry, selection and setup are borrowed for this call.
    uint8_t registry[256]{}, setup[64]{}, selections[24 * 48]{}, preset[8 + 0x214]{};
    put(preset, 8u);
    put(preset + 4, 1u);
    put(registry + at_of("preview/presets.list"), &preset[0]);
    frame.gpr[2] = reinterpret_cast<uintptr_t>(setup);
    frame.gpr[3] = reinterpret_cast<uintptr_t>(selections);
    stack[0] = stack[1] = reinterpret_cast<uintptr_t>(registry);
    KilnGameFuncCall call{};
    call.size = sizeof call, call.func_id = kiln::gate::functions::preview::appearancePrefix::kStableId;
    call.frame = &frame, call.caller = source;
    for (const auto phase : {KILN_GF_PHASE_BEFORE, KILN_GF_PHASE_AFTER})
        for (const Sub& s : g_subs)
            if (s.id == call.func_id && s.phase == phase) s.fn(&call, s.user);
    std::memcpy(p.options.data(), records, at_of("preview/play.prefix_bytes"));
}
void update(Preview& p, uintptr_t caller = kFromTheGame, Actor* meanwhile = nullptr, uintptr_t source = kLocal, uint16_t slot = 0) {
    produce(p, source, slot);
    around(p, KILN_GF_PHASE_BEFORE, caller);
    if (meanwhile) evaluate(*meanwhile, true);
    evaluate(p.figure, true);
    std::memcpy(g_game->locals_of(p.figure.pose), p.figure.finished.data(), kJ * 48);
    Span out{g_game->matrices_of(p.figure.pose), kJ}, in{g_game->locals_of(p.figure.pose), kJ};
    run_links<2>(&out, &in, g_game->player_hierarchy.data());
    around(p, KILN_GF_PHASE_AFTER, caller);
}
void steps(int n) {
    for (int i = 0; i < n; ++i) step();
}

void start(uint32_t characters) {
    g_game = new Game();
    g_game->room(characters * 6 + 64);
    for (uint32_t i = 0; i < characters; ++i) g_game->add(1000 + i);
    fake_core();
    kop::init(&g_api, kSelf);
    kbl::layer_init(&g_api, kSelf);
    assert(kop::pose_register(&g_api, kSelf) == KILN_OK && kbl::layer_register(&g_api, kSelf) == KILN_OK && g_layer && g_own);
    kop::ready(&g_caps, &g_world);
    kbl::layer_ready(&g_caps, &g_world);
    for (const char* row : {"visuals.own_bones", "visuals.bone_layer", "visuals.body_proportions", "visuals.body_preview"}) assert(g_rows.at(row) == KILN_CAP_AVAILABLE);
}
void stop() {
    kbl::layer_unload();
    kop::unload();
    assert(g_wraps.empty() && g_taps.empty() && g_subs.empty() && !g_link && !g_game->wrong);
}
bool nothing_in_the_game() { return g_wraps.empty() && g_taps.empty() && g_subs.empty() && !g_link; }
int said(const std::string& words) {
    std::lock_guard lock(g_log_mu);
    return static_cast<int>(std::count_if(g_log.begin(), g_log.end(), [&](const std::string& l) { return l.find(words) != std::string::npos; }));
}

// ---- files and rows ----
void add16(std::vector<uint8_t>& v, uint32_t x) { v.push_back(x & 0xff), v.push_back(x >> 8 & 0xff); }
void add32(std::vector<uint8_t>& v, uint32_t x) { add16(v, x), add16(v, x >> 16); }
void addf(std::vector<uint8_t>& v, float f) { add32(v, get<uint32_t>(&f)); }

// Set `number` on skeleton `id`: bones 0.1 m apart, the first on joint `on`.
std::vector<uint8_t> set_file(uint32_t number, uint8_t id, uint16_t on, uint32_t bones) {
    std::vector<uint8_t> v{'K', 'B', 'N', '1'};
    add16(v, 1), add16(v, kJ), add16(v, bones), add16(v, 0);
    v.insert(v.end(), 16, id), v.insert(v.end(), 16, 0);
    add32(v, number);
    std::vector<uint16_t> parents;
    for (uint32_t i = 0; i < bones; ++i) {
        parents.push_back(static_cast<uint16_t>(i ? kJ + i - 1 : on));
        add16(v, parents.back()), add16(v, 0);
        for (float f : {0.f, 0.f, 0.f, 1.f, 0.1f, 0.f, 0.f, 1.f, 1.f, 1.f}) addf(v, f);
        add32(v, 0);
    }
    v.push_back(0);
    g_game->skeletons[id] = parents;
    return v;
}
// One second in 31 frames: each joint turns about z from 0 to `degrees`. For set skeleton `id` (0: the player's bones only).
std::vector<uint8_t> clip_file(uint8_t id, const std::vector<uint16_t>& joints, float degrees) {
    std::vector<uint8_t> v{'K', 'B', 'C', '1'};
    add16(v, 1), add16(v, 30), add16(v, 31), add16(v, static_cast<uint32_t>(joints.size())), add16(v, 0), add16(v, 6), addf(v, 1);
    v.insert(v.end(), 16, id);
    uint32_t at = static_cast<uint32_t>(v.size() + joints.size() * 12);
    for (uint16_t j : joints) add16(v, j), v.push_back(kbc::kTurn), v.push_back(0), addf(v, 1), add32(v, at), at += 31 * 8;
    for (size_t t = 0; t < joints.size(); ++t)
        for (int f = 0; f < 31; ++f) {
            const float half = degrees * static_cast<float>(f) / 30.f * kPi / 360.f;
            for (float x : {0.f, 0.f, std::sin(half), std::cos(half)}) add16(v, static_cast<uint32_t>(std::lround(x * 32767)) & 0xffff);
        }
    return v;
}
void give_set(KilnOwner owner, uint32_t number, const std::vector<uint8_t>& bytes, const char* name) {
    const KilnOwnBonesFile f{number, static_cast<uint32_t>(bytes.size()), bytes.data(), str(name)};
    assert(g_own->set_sets(owner, &f, 1, sizeof f) == KILN_OK);
}
void give_clip(KilnOwner owner, uint32_t number, const std::vector<uint8_t>& bytes, const char* name) {
    const KilnOwnBonesFile f{number, static_cast<uint32_t>(bytes.size()), bytes.data(), str(name)};
    assert(g_own->set_clips(owner, &f, 1, sizeof f) == KILN_OK);
    const KilnBoneClipFile p{number, 0, bytes.data(), bytes.size(), str(name)};
    assert(g_layer->clips(owner, &p, 1, sizeof p) == KILN_OK);
}
void play(KilnOwner owner, uint32_t entity, uint32_t clip, float place, int64_t started = 0) {
    KilnBoneClipRow r{};
    r.clip = clip, r.weight = 1, r.speed = 1, r.place = place, r.start_ms = started;
    assert(g_layer->playing(owner, entity, &r, 1, sizeof r) == KILN_OK);
    KilnOwnBonesClip o{};
    static_assert(sizeof o == sizeof r);
    std::memcpy(&o, &r, sizeof o);
    assert(g_own->set_playing(owner, entity, &o, 1, sizeof o) == KILN_OK);
}
void size(uint32_t entity, const std::vector<KilnBoneSizeRow>& rows) {
    assert(g_layer->proportions(kMod, entity, rows.data(), static_cast<uint32_t>(rows.size()), sizeof(KilnBoneSizeRow)) == KILN_OK);
}
float degrees(const float* joint) { return 2 * std::atan2(joint[2], joint[3]) * 180.f / kPi; }
float axis_length(const float* matrix, int row) { return kbl::length_of({matrix[row * 4], matrix[row * 4 + 1], matrix[row * 4 + 2]}); }
uint32_t own_pose(uint32_t entity) {
    kop::OwnPoseRef ref;
    uint32_t n = 0;
    return kop::own_poses(entity, &ref, 1, &n) && n ? ref.pose : 0;
}
bool as_the_game_has_it(Actor& a) {
    for (uint32_t j = 0; j < kJ; ++j)
        if (std::memcmp(&a.finished[j * 12], a.game.turns + j * 4, 16) || std::memcmp(&a.finished[j * 12 + 4], a.game.places + j * 4, 16) ||
            std::memcmp(&a.finished[j * 12 + 8], a.game.sizes + j * 4, 16))
            return false;
    return true;
}

// ---- the scenarios ----

// Nobody uses it: nothing in the game, not one call into the core, not one line. After the last user the same again.
void unused() {
    start(40);
    steps(3);
    const uint64_t calls = g_calls;
    steps(200);
    assert(nothing_in_the_game() && g_calls == calls && g_log.empty() && g_posted.empty() && !g_game->creates);
    for (auto& a : g_game->actors) assert(as_the_game_has_it(*a));

    // An outline reads only the body it watches. It must not start graph or matrix modification.
    double at[3]{};
    float turn[4]{}, scale[3]{}, palette[kJ * 16]{};
    auto read = [&](uint32_t cap) { return g_layer->silhouette(1000, at, turn, scale, palette, cap); };
    assert(!read(kJ - 1));
    steps(2);
    assert(nothing_in_the_game() && g_calls == calls);
    assert(!read(kJ)); // wait for the first matching pose
    steps(4);
    assert(read(kJ) == kJ && !g_link && g_taps.empty() && !g_game->creates);
    assert(std::memcmp(palette, g_game->matrices_of(g_game->find(1000)->pose), sizeof palette) == 0);
    for (auto& actor : g_game->actors) assert(as_the_game_has_it(*actor));
    g_layer->silhouette(1000, nullptr, nullptr, nullptr, nullptr, 0);
    steps(3);
    assert(nothing_in_the_game());
    const uint64_t idle_calls = g_calls;
    steps(60);
    assert(g_calls == idle_calls);

    const auto set = set_file(1, 9, 17, 3), clip = clip_file(9, {5, 102}, 90);
    give_set(kMod, 1, set, "mymod:line");
    give_clip(kMod, 2, clip, "mymod:wave");
    steps(3);
    assert(nothing_in_the_game() && g_calls == idle_calls);  // files alone are no use of it

    play(kMod, 1000, 2, 1);
    size(1000, {{17, 0, 1, 1.5f}});
    g_parts = {{1000, 1}};
    g_moving = false;  // a character that stands still: the layer has to come and go by itself
    steps(4);
    Actor& a = *g_game->find(1000);
    assert(g_wraps.size() == 3 && g_taps.size() == 1 && g_link && own_pose(1000));
    assert(std::fabs(degrees(&a.finished[5 * 12]) - 90) < 0.1f && as_the_game_has_it(*g_game->find(1001)));
    assert(g_layer->playing(kMod, 1000, nullptr, 0, 0) == KILN_OK && g_layer->proportions(kMod, 1000, nullptr, 0, 0) == KILN_OK);
    assert(g_own->set_playing(kMod, 1000, nullptr, 0, 0) == KILN_OK);
    g_parts.clear();
    steps(5);
    assert(as_the_game_has_it(a) && g_taps.empty() && !g_link && g_game->releases == 1 && g_wraps.size() == 1);
    steps(620);  // the pose stage stays ten seconds for whoever comes back
    assert(nothing_in_the_game() && g_posted.empty());
    const uint64_t after = g_calls;
    steps(200);
    assert(g_calls == after && nothing_in_the_game());
    stop();
}

// Both services and the clock of the managed side: a clip that moves a bone of the player's and one of the mod's own, the
// player's clip under the own bone, a turn by code on both, and thickness on the matrices of both poses.
void drawn() {
    start(3);
    give_set(kMod, 1, set_file(1, 9, 17, 3), "mymod:line");
    give_clip(kMod, 2, clip_file(9, {17, 102}, 90), "mymod:wave");
    g_parts = {{1001, 1}};
    // started half a second ago by the clock the managed side stamps it with; GetTickCount64 stands hours apart here
    play(kMod, 1001, 2, NAN, kbr::clock_ms() - 500);
    size(1001, {{17, 0, 1, 1.5f}, {40, 0, 1, 2}});
    steps(3);
    Actor& a = *g_game->find(1001);
    const uint32_t pose = own_pose(1001);
    assert(pose && g_game->poses.at(pose).joints == kJ + 3);
    const float* own = g_game->locals_of(pose);
    const float player = degrees(&a.finished[17 * 12]), mods = degrees(own + 102 * 12);
    std::printf("  half a second in: %.1f and %.1f degrees\n", player, mods);
    assert(player > 44 && player < 85 && mods > 44 && mods < 85 && std::fabs(player - mods) < 10);
    assert(!std::memcmp(own, a.finished.data(), kJ * 48));  // the own pose's first 102 are the character's, layer and all

    play(kMod, 1001, 2, 1);
    steps(2);
    const float *mine = g_game->matrices_of(own_pose(1001)), *body = g_game->matrices_of(a.pose);
    for (const float* m : {mine, body}) {
        assert(std::fabs(axis_length(m + 17 * 16, 0) - 1.5f) < 1e-3f && std::fabs(axis_length(m + 17 * 16, 1) - 1.5f) < 1e-3f);  // the head: all axes
        assert(std::fabs(axis_length(m + 40 * 16, 0) - 1) < 1e-3f && std::fabs(axis_length(m + 40 * 16, 1) - 2) < 1e-3f);
        assert(std::fabs(axis_length(m + 41 * 16, 1) - 1) < 1e-3f);
    }
    assert(std::fabs(axis_length(mine + 103 * 16, 1) - 1.5f) < 1e-3f);  // an own bone under the head: the head's
    assert(std::fabs(axis_length(g_game->matrices_of(g_game->find(1000)->pose) + 17 * 16, 1) - 1) < 1e-6f);

    // the same turn by code goes to both through their own rows
    KilnBoneTurnRow t{};
    t.joint = 5, t.flags = KILN_BONE_TURN, t.weight = 1, t.turn[2] = t.turn[3] = std::sqrt(0.5f);
    assert(g_layer->turns(kMod, 1001, &t, 1, sizeof t) == KILN_OK);
    KilnOwnBonesTurn o{};
    std::memcpy(&o, &t, sizeof o);
    o.set = 1, o.joint = 103;
    assert(g_own->set_turns(kMod, 1001, &o, 1, sizeof o) == KILN_OK);
    steps(2);
    assert(std::fabs(degrees(&a.finished[5 * 12]) - 90) < 0.1f && std::fabs(degrees(g_game->locals_of(own_pose(1001)) + 103 * 12) - 90) < 0.1f);
    // and is refused by both, whole, with a number no body has
    t.offset[0] = o.offset[0] = 1e30f;
    assert(g_layer->turns(kMod, 1001, &t, 1, sizeof t) == KILN_ERR_INVALID_ARGUMENT && g_own->set_turns(kMod, 1001, &o, 1, sizeof o) == KILN_ERR_INVALID_ARGUMENT);

    // a mod that stops takes only its own along
    KilnBoneSizeRow thick{40, 0, 1, 3};
    assert(g_layer->proportions(kOther, 1000, &thick, 1, sizeof thick) == KILN_OK);
    kbl::layer_retire(kMod), kop::retire(kMod);
    steps(4);
    assert(!own_pose(1001) && as_the_game_has_it(a) && std::fabs(axis_length(g_game->matrices_of(g_game->find(1000)->pose) + 40 * 16, 1) - 3) < 1e-3f);
    stop();
}

// Longer legs lift the hips, but not off what the game has put them on. What the game says of a character is read out of
// its own components, laid out as the newest client build has them.
void hips() {
    start(2);
    Actor& a = *g_game->find(1000);
    std::vector<KilnBoneSizeRow> legs;
    for (uint16_t j : {2, 3, 4, 6, 7, 8}) legs.push_back({j, 0, 1.2f, 1});
    size(1000, legs);
    const auto pelvis = [&] { return a.finished[1 * 12 + 5]; };
    const float rest = a.game.places[1 * 4 + 1];
    auto& actor = a.component("ClientActor");
    const std::string playback = "keen::actor::ActionSequencePlaybackContext";
    uint8_t* current = actor.data() + member("keen::ecs::BaseActor", "currentState");
    uint8_t* context = actor.data() + member("keen::ecs::BaseActor", "currentAction") + member("keen::actor::ActionSequence", "playbackContext");
    uint8_t *set = context + member(playback, "setStateMask"), *unset = context + member(playback, "unsetStateMask"),
            *plays = context + member(playback, "state");
    const uint8_t active = static_cast<uint8_t>(1u << member("keen::actor::ActionSequenceFlags", "IsActive"));
    // long enough for the hips to get there; false: they jumped more than a hand's breadth in a step of 20 ms
    const auto settle = [&] {
        float last = pelvis(), most = 0;
        for (int i = 0; i < 20; ++i) {
            std::this_thread::sleep_for(std::chrono::milliseconds(20));
            step();
            most = std::max(most, std::fabs(pelvis() - last));
            last = pelvis();
        }
        return most < 0.08f;
    };
    steps(3);
    const float lifted = pelvis();
    std::printf("  hips at %.3f, with longer legs %.3f\n", rest, lifted);
    assert(lifted > rest + 0.1f);
    const auto stays = [&](const char* what) {
        const bool smooth = settle();
        if (smooth && std::fabs(pelvis() - rest) < 1e-3f) return true;
        return std::fprintf(stderr, "%s: hips at %.3f, smooth %d\n", what, pelvis(), smooth), false;
    };
    const auto follow = [&](const char* what) {
        const bool smooth = settle();
        if (smooth && std::fabs(pelvis() - lifted) < 1e-3f) return true;
        return std::fprintf(stderr, "%s: hips at %.3f, smooth %d\n", what, pelvis(), smooth), false;
    };

    // most sit by an action sequence, which `currentState` never says
    put(set, state("Sitting"));
    assert(follow("a sequence that does not run"));
    *plays = active;
    assert(stays("sitting by a sequence"));
    put(set, uint64_t{0});
    assert(follow("up again"));
    for (const char* flag : {"Sitting", "Sleeping", "Dead", "Climbing", "ClimbingTransition", "Attached", "AttachedToHook", "HangGliding"}) {
        put(current, state(flag) | state("Grounded"));
        assert(stays(flag));
        put(unset, state(flag));  // a sequence takes it away
        assert(follow((std::string(flag) + ", taken away by a sequence").c_str()));
        put(unset, uint64_t{0});
    }
    for (const char* flag : {"Grounded", "Jumping", "Falling", "Dodging", "Flying", "UnderWater"}) {
        put(current, state(flag));
        assert(follow(flag));
    }

    // a rider has no state of its own: it hangs on the mount
    auto& hangs = a.component("EntityAttachment");
    assert(follow("a component that names nothing"));
    put(hangs.data() + member("keen::ecs::EntityAttachment", "attachedToEntityId"), uint32_t{1001});
    assert(stays("riding"));
    a.components.erase(hash_of("EntityAttachment"));
    assert(follow("off the mount"));

    // what the server sent of it, where the client has no actor of its own for it
    a.components.erase(hash_of("ClientActor"));
    auto& sent = a.component("NetworkActor");
    put(sent.data() + member("keen::ecs::NetworkActor", "setStateMask"), state("Sitting"));
    sent[static_cast<size_t>(member("keen::ecs::NetworkActor", "currentActionState"))] = active;
    assert(stays("sitting, as the server says"));
    a.components.erase(hash_of("NetworkActor"));
    assert(stays("nothing to be read: as it was"));
    assert(said("can't be read") == 0);

    // a head of another size asks for none of that
    size(1000, {{17, 0, 1.2f, 1.2f}});
    steps(3);
    const uint64_t calls = g_calls;
    steps(50);
    assert(g_calls == calls);
    stop();
}

// Proportions lengths end-to-end on the real two-pass 104-aligned player pose stack: the reported body shape
// (length-only, no thickness) visibly changes finished joints and model matrices, logs once, and restores cleanly.
void lengths() {
    start(2);
    Actor& a = *g_game->find(1000);
    Actor& plain = *g_game->find(1001);
    steps(2);
    const auto rest_m = std::vector<float>(g_game->matrices_of(a.pose), g_game->matrices_of(a.pose) + kJ * 16);
    std::vector<KilnBoneSizeRow> rows;
    for (uint16_t j : {2, 3, 4, 6, 7, 8}) rows.push_back({j, 0, 1.4f, 1.f});
    for (uint16_t j : {39, 69}) rows.push_back({j, 0, 2.f, 1.f});
    for (uint16_t j : {40, 41, 42, 43, 67, 68, 70}) rows.push_back({j, 0, 1.5f, 1.f});
    g_moving = false;  // standing still: force byte must carry through pass 0 into pass 1
    size(1000, rows);
    steps(3);
    assert(said("body proportions draw lengths here") == 1);
    assert(said("body proportions draw thickness here") == 0);
    assert(said("lengths were asked for") == 0);
    // local places changed in finished joints, and model matrices moved accordingly
    assert(std::fabs(a.finished[40 * 12 + 4] - a.game.places[40 * 4] * 2.f) < 1e-4f);
    assert(std::fabs(a.finished[70 * 12 + 4] - a.game.places[70 * 4] * 2.f) < 1e-4f);
    assert(std::fabs(a.finished[41 * 12 + 4] - a.game.places[41 * 4] * 1.5f) < 1e-4f);
    assert(std::fabs(a.finished[71 * 12 + 4] - a.game.places[71 * 4] * 1.5f) < 1e-4f);
    assert(std::fabs(a.finished[3 * 12 + 4] - a.game.places[3 * 4] * 1.4f) < 1e-4f);
    const float* m = g_game->matrices_of(a.pose);
    // toes stayed at the floor height while hips lifted
    assert(std::fabs(m[5 * 16 + 13] - rest_m[5 * 16 + 13]) < 1e-3f);
    assert(m[1 * 16 + 13] > rest_m[1 * 16 + 13] + 0.2f);
    // another character stays plain
    assert(as_the_game_has_it(plain));
    // removing proportions brings the game's pose back
    size(1000, {});
    steps(4);
    assert(as_the_game_has_it(a));
    assert(said("body proportions draw lengths here") == 1);
    stop();
}

// Lengths asked for while the pose stack does not match what Kiln expects: one clear warning, no fake drawn line.
void lengths_rejected() {
    start(1);
    g_eval_depth = 0;  // rejected by top_frame()
    size(1000, {{39, 0, 2.f, 1.f}});
    steps(70);
    assert(said("body proportions draw lengths here") == 0);
    assert(said("lengths were asked for, but can't be drawn: the game's pose stack did not match") == 1);
    steps(70);
    assert(said("lengths were asked for") == 1);
    stop();
}

// Lengths asked for when pass 1 never runs for a two-pass instance: one clear warning naming the pass mismatch.
void lengths_wrong_pass() {
    start(1);
    g_eval_skip_pass1 = true;
    size(1000, {{39, 0, 2.f, 1.f}});
    steps(70);
    assert(said("body proportions draw lengths here") == 0);
    assert(said("lengths were asked for, but can't be drawn: the pose tap saw pass 0 while the instance expected pass 1") == 1);
    stop();
}

// Lengths asked for when the tap is never reached: one clear warning.
void lengths_unreached() {
    start(1);
    g_eval_skip_tap = true;
    size(1000, {{39, 0, 2.f, 1.f}});
    steps(70);
    assert(said("body proportions draw lengths here") == 0);
    assert(said("lengths were asked for, but can't be drawn: the pose tap was not reached") == 1);
    stop();
}

// Lengths asked for when visuals.body_proportions is off (held by the client gate): refused with one clear warning.
void lengths_unavailable() {
    g_game = new Game();
    g_game->room(64);
    g_game->add(1000);
    fake_core();
    g_caps.find = [](KilnStr name, KilnCapRow* out) -> KilnResult {
        if (text(name) != "visuals.body_proportions") return KILN_ERR_NOT_FOUND;
        out->state = KILN_CAP_UNAVAILABLE, out->reason = KILN_CAP_REASON_POLICY;
        out->text = str(KILN_CAP_GATE_TEXT "check");
        return KILN_OK;
    };
    kop::init(&g_api, kSelf);
    kbl::layer_init(&g_api, kSelf);
    assert(kop::pose_register(&g_api, kSelf) == KILN_OK && kbl::layer_register(&g_api, kSelf) == KILN_OK);
    kop::ready(&g_caps, &g_world);
    kbl::layer_ready(&g_caps, &g_world);
    const KilnBoneSizeRow row{39, 0, 2.f, 1.f};
    assert(g_layer->proportions(kMod, 1000, &row, 1, sizeof row) == KILN_ERR_UNAVAILABLE);
    assert(g_layer->proportions(kMod, 1000, &row, 1, sizeof row) == KILN_ERR_UNAVAILABLE);
    assert(said("lengths were asked for, but can't be drawn here (visuals.body_proportions is off)") == 1);
    stop();
}

// A game call that faults (kiln.world's own guard would catch it past the lock): the lock is free, the stages are out, the
// row says so, and the characters are the game's again.
void fault(const char* call, bool layer) {
    start(4);
    give_set(kMod, 1, set_file(1, 9, 17, 3), "mymod:line");
    if (layer) size(1000, {{17, 0, 1, 1.5f}});
    else g_parts = {{1000, 1}};
    if (std::string_view(call) == "release") steps(4), g_parts.clear();
    g_faults_in = call;
    steps(6);
    assert(g_faulted == 1);
    std::atomic<bool> back{false};
    std::thread other([&] {  // hangs here with the lock left behind
        KilnOwnBonesStatus s{};
        s.size = sizeof s;
        KilnBoneStatus l{};
        l.size = sizeof l;
        assert(g_own->status(&s) == KILN_OK && g_layer->status(&l) == KILN_OK && (layer || kop::pose_for(1000, 1) == 0));
        back = true;
    });
    for (int i = 0; i < 500 && !back; ++i) std::this_thread::sleep_for(std::chrono::milliseconds(10));
    if (!back) std::fprintf(stderr, "the lock was never given back\n"), std::abort();
    other.join();
    steps(3);
    assert(nothing_in_the_game() && said("faulted") >= 1);
    assert(g_rows.at(layer ? "visuals.bone_layer" : "visuals.own_bones") == KILN_CAP_UNAVAILABLE);
    assert(g_rows.at(layer ? "visuals.own_bones" : "visuals.bone_layer") == KILN_CAP_AVAILABLE);
    steps(20);
    assert(g_faulted == 1 && nothing_in_the_game());
    stop();
}

// kiln.world takes a stage out (its budget): it is noticed, said and not asked for again.
void stopped() {
    start(2);
    give_set(kMod, 1, set_file(1, 9, 17, 3), "mymod:line");
    g_parts = {{1000, 1}, {1001, 1}};
    size(1000, {{17, 0, 1, 1.5f}});
    steps(5);
    assert(g_wraps.size() == 3);
    g_stage_stopped = "over its budget";
    steps(1100);
    assert(nothing_in_the_game() && said("over its budget") >= 2 && !kop::pose_for(1000, 1));
    assert(g_rows.at("visuals.own_bones") == KILN_CAP_UNAVAILABLE && g_rows.at("visuals.bone_layer") == KILN_CAP_UNAVAILABLE);
    stop();
}

// More characters than a step has time for: every one goes on, the longest waiting first, and the log says so once, by name.
void crowd() {
    start(40);
    give_set(kMod, 1, set_file(1, 9, 17, 3), "mymod:line");
    give_clip(kMod, 2, clip_file(0, {5}, 360), "mymod:wave");
    for (uint32_t i = 0; i < 40; ++i) g_parts.push_back({1000 + i, 1}), play(kMod, 1000 + i, 2, NAN, kbr::clock_ms());
    g_submit_takes = std::chrono::microseconds(60), g_instance_takes = std::chrono::microseconds(30);
    steps(10);
    std::map<uint32_t, uint32_t> before;
    std::map<uint32_t, uint32_t> moved;
    std::map<uint32_t, float> last;
    for (const auto& [e, s] : g_parts) before[e] = own_pose(e) ? g_game->poses.at(own_pose(e)).submits : 0;
    constexpr uint32_t kSteps = 100;
    for (uint32_t i = 0; i < kSteps; ++i) {
        std::this_thread::sleep_for(std::chrono::milliseconds(2));
        step();
        for (auto& a : g_game->actors)
            if (const float now = a->finished[5 * 12 + 2]; now != last[a->id]) ++moved[a->id], last[a->id] = now;
    }
    uint32_t least = ~0u, most = 0, slowest = ~0u, fastest = 0;
    for (const auto& [e, s] : g_parts) {
        assert(own_pose(e));
        const uint32_t n = g_game->poses.at(own_pose(e)).submits - before[e];
        least = std::min(least, n), most = std::max(most, n);
        slowest = std::min(slowest, moved[e]), fastest = std::max(fastest, moved[e]);
    }
    std::printf("  of %u steps: own poses %u to %u, layers %u to %u\n", kSteps, least, most, slowest, fastest);
    assert(least < kSteps && slowest < kSteps);  // there really was no time for all
    assert(least >= 2 && slowest >= 2);          // in their order only, the last ones would never move at all
    assert(said("have time for") + said("has time for") == 2 && said("Bone sets: mymod:line") == 1 && said("Clips: mymod:wave") == 1);
    stop();
}

// Two characters, and a step has time for one of them only: the other's change comes in the next one and is not taken for
// done, though nothing about it moves by itself (no clip).
void late() {
    start(2);
    for (uint32_t e : {1000u, 1001u}) size(e, {{17, 0, 1.5f, 1}});
    steps(3);
    const auto eye = [](uint32_t e) { return g_game->find(e)->finished[25 * 12 + 4]; };
    const float was = eye(1000);
    assert(was == eye(1001));
    g_instance_takes = kbr::kSliceTime * 2;  // finding an instance alone takes the whole step
    for (uint32_t e : {1000u, 1001u}) size(e, {{17, 0, 3, 1}});
    step();
    assert((eye(1000) != was) + (eye(1001) != was) == 1);
    steps(2);
    assert(eye(1000) != was && eye(1000) == eye(1001));
    stop();
}

// Far more than the old tables held: 300 characters, three sets on some, 60 clips and 3000 turns on one. Nothing is left out.
void many() {
    start(300);
    std::vector<std::vector<uint8_t>> files;
    std::vector<KilnOwnBonesFile> sets;
    std::vector<KilnBoneClipFile> clips;
    for (uint32_t i = 0; i < 1500; ++i) files.push_back(set_file(i + 1, static_cast<uint8_t>(1 + i % 200), 17, 2));
    for (uint32_t i = 0; i < 1500; ++i) sets.push_back({i + 1, static_cast<uint32_t>(files[i].size()), files[i].data(), str("mymod:set")});
    assert(g_own->set_sets(kMod, sets.data(), 1500, sizeof sets[0]) == KILN_OK);
    std::vector<std::vector<uint8_t>> clip_bytes;
    for (uint16_t i = 0; i < 60; ++i) clip_bytes.push_back(clip_file(0, {static_cast<uint16_t>(30 + i)}, 90));
    for (uint32_t i = 0; i < 60; ++i) clips.push_back({i + 1, 0, clip_bytes[i].data(), clip_bytes[i].size(), str("mymod:clip")});
    assert(g_layer->clips(kMod, clips.data(), 60, sizeof clips[0]) == KILN_OK);
    for (uint32_t i = 0; i < 300; ++i) size(1000 + i, {{17, 0, 1, 1.5f}});
    for (uint32_t s = 1498; s <= 1500; ++s)
        for (uint32_t i = 0; i < 100; ++i) g_parts.push_back({1000 + i, s});
    std::vector<KilnBoneClipRow> playing;
    for (uint32_t i = 0; i < 60; ++i) playing.push_back({i + 1, static_cast<int32_t>(i), 1, 1, 1, 0, 0, 0, 0, 0});
    assert(g_layer->playing(kMod, 1299, playing.data(), 60, sizeof playing[0]) == KILN_OK);
    KilnBoneTurnRow little{};
    little.joint = 5, little.flags = KILN_BONE_TURN, little.weight = 1;
    little.turn[2] = std::sin(0.03f * kPi / 360), little.turn[3] = std::cos(0.03f * kPi / 360);  // 3000 of these: 90 degrees
    const std::vector<KilnBoneTurnRow> turns(3000, little);
    assert(g_layer->turns(kMod, 1299, turns.data(), 3000, sizeof little) == KILN_OK);
    // How many steps all of this takes is the machine's business: a step builds what it has time for (400 us, the longest
    // waiting first and always at least one), so a busy machine under ASan needs hundreds of them. Stepped until
    // everything below stands, with an end far past what one character a step takes.
    const auto all_stand = [] {
        for (auto& a : g_game->actors)
            if (std::fabs(axis_length(g_game->matrices_of(a->pose) + 17 * 16, 1) - 1.5f) >= 1e-3f) return false;
        for (uint32_t i = 0; i < 100; ++i) {
            kop::OwnPoseRef refs[4];
            uint32_t n = 0;
            if (!kop::own_poses(1000 + i, refs, 4, &n) || n != 3) return false;
            for (uint32_t k = 0; k < 3; ++k)
                if (std::fabs(axis_length(g_game->matrices_of(refs[k].pose) + 103 * 16, 1) - 1.5f) >= 1e-3f) return false;
        }
        const Actor& a = *g_game->find(1299);
        for (uint32_t j = 30; j < 90; ++j)
            if (std::fabs(degrees(&a.finished[j * 12]) - 90) >= 0.1f) return false;
        return std::fabs(degrees(&a.finished[5 * 12]) - 90) < 1;
    };
    int taken = 0;
    for (; taken < 3000 && !all_stand(); ++taken) step();
    // Keep the original 60 steps even on a fast machine. Once the poses have stood, a later loss at step 60
    // must fail the assertions below, without giving it another chance to settle.
    if (taken < 60) {
        steps(60 - taken);
        taken = 60;
    }
    std::printf("  many: stepped %d times\n", taken);
    for (auto& a : g_game->actors) assert(std::fabs(axis_length(g_game->matrices_of(a->pose) + 17 * 16, 1) - 1.5f) < 1e-3f);
    for (uint32_t i = 0; i < 100; ++i) {
        kop::OwnPoseRef refs[4];
        uint32_t n = 0;
        assert(kop::own_poses(1000 + i, refs, 4, &n) && n == 3);
        for (uint32_t k = 0; k < 3; ++k) assert(std::fabs(axis_length(g_game->matrices_of(refs[k].pose) + 103 * 16, 1) - 1.5f) < 1e-3f);
    }
    Actor& a = *g_game->find(1299);
    for (uint32_t j = 30; j < 90; ++j)
        if (const float at = degrees(&a.finished[j * 12]); std::fabs(at - 90) >= 0.1f) {
            std::fprintf(stderr, "joint %u stands at %.2f\n", j, at);
            assert(!"every clip moves its bone");
        }
    assert(std::fabs(degrees(&a.finished[5 * 12]) - 90) < 1);
    stop();
}

// A skeleton the game can't open: said once by the set's name, and tried less and less often.
void refused() {
    start(2);
    give_set(kMod, 1, set_file(1, 9, 17, 3), "mymod:line");
    g_game->refuse = true;
    g_parts = {{1000, 1}, {1001, 1}};
    steps(5000);
    std::printf("  %u tries for two characters in 5000 steps\n", g_game->creates);
    assert(g_game->creates <= 16 && said("mymod:line") == 1 && !kop::pose_for(1000, 1));
    g_game->refuse = false;
    steps(4000);
    assert(kop::pose_for(1000, 1) && kop::pose_for(1001, 1) && said("mymod:line") == 1);
    const std::vector<uint8_t> bad(100, 1);
    const KilnOwnBonesFile f{3, 100, bad.data(), str("mymod:broken")};
    assert(g_own->set_sets(kMod, &f, 1, sizeof f) == KILN_ERR_INVALID_ARGUMENT && said("mymod:broken") == 1);
    const KilnBoneClipFile c{3, 0, bad.data(), 100, str("mymod:broken")};
    assert(g_layer->clips(kMod, &c, 1, sizeof c) == KILN_OK && said("mymod:broken") == 2);
    stop();
}

// The game's workers, two services' callers and mods coming and going at once (TSan).
void threads() {
    start(16);
    give_set(kMod, 1, set_file(1, 9, 17, 3), "mymod:line");
    give_clip(kMod, 2, clip_file(9, {5, 102}, 90), "mymod:wave");
    g_threads = 4;
    for (uint32_t i = 0; i < 16; ++i) g_parts.push_back({1000 + i, 1});
    std::atomic<bool> end{false};
    std::thread rows([&] {
        for (uint32_t n = 0; !end; ++n) {
            const uint32_t e = 1000 + n % 16;
            if (n % 3) play(kMod, e, 2, NAN, kbr::clock_ms());
            else g_layer->playing(kMod, e, nullptr, 0, 0), g_own->set_playing(kMod, e, nullptr, 0, 0);
            size(e, n % 5 ? std::vector<KilnBoneSizeRow>{{3, 0, 1.1f, 1.2f}} : std::vector<KilnBoneSizeRow>{});
            if (n % 97 == 0) kbl::layer_retire(kMod), give_clip(kMod, 2, clip_file(9, {5, 102}, 90), "mymod:wave");
        }
    });
    std::thread asks([&] {
        KilnBoneDrawn d{};
        KilnOwnBonesDrawn o{};
        o.size = sizeof o;
        KilnBoneStatus s{};
        s.size = sizeof s;
        for (uint32_t n = 0; !end; ++n) (void)g_layer->drawn(1000 + n % 16, 5, &d), (void)g_own->drawn(1000 + n % 16, 1, 102, &o), (void)g_layer->status(&s);
    });
    for (const auto until = kbr::Clock::now() + std::chrono::seconds(4); kbr::Clock::now() < until;) step();
    end = true;
    rows.join(), asks.join();
    assert(said("faulted") == 0);
    stop();
}

KilnResult show(KilnOwner owner, float height, const std::vector<KilnBoneSizeRow>& rows) {
    return g_layer->preview(owner, height, rows.data(), static_cast<uint32_t>(rows.size()), sizeof(KilnBoneSizeRow));
}
bool same(const float* a, const float* b, uint32_t floats) {
    for (uint32_t i = 0; i < floats; ++i)
        if (std::fabs(a[i] - b[i]) > 1e-4f) return false;
    return true;
}

// The figure in the game's own character preview: the shape is on it with the next picture, the same way as on the character
// in the world, on both graphs the game gives it, and on nobody else.
void figure() {
    start(2);
    KilnBoneStatus status{};
    status.size = sizeof status;
    assert(nothing_in_the_game() && g_layer->status(&status) == KILN_OK && (status.flags & KILN_BONE_STATUS_PREVIEW));
    Preview barber(true), bag(false);
    Actor& world = *g_game->find(1000);
    for (Preview* p : {&barber, &bag}) {
        update(*p);
        assert(as_the_game_has_it(p->figure));
    }
    const std::vector<float> plain(barber.matrices(), barber.matrices() + kJ * 16);
    const std::vector<KilnBoneSizeRow> rows = {{2, 0, 1.2f, 1}, {3, 0, 1.2f, 1}, {6, 0, 1.2f, 1}, {7, 0, 1.2f, 1}, {17, 0, 1, 1.3f}, {40, 0, 1.1f, 2}};

    // in at once and without a step: the character creator has no world
    assert(show(kMod, 1.25f, rows) == KILN_OK);
    assert(g_subs.size() == 3 && g_taps.size() == 1 && g_link && g_wraps.empty() && !g_step);
    for (Preview* p : {&barber, &bag})
        for (int again = 0; again < 3; ++again) {
            update(*p, kFromTheGame, &world);
            const float* m = p->matrices();
            assert(std::fabs(p->figure.finished[3 * 12 + 4] - 0.42f * 1.2f) < 1e-5f);                                      // a longer thigh
            assert(std::fabs(axis_length(m + 17 * 16, 0) - 1.3f * 1.25f) < 1e-3f);                                       // the head
            assert(std::fabs(axis_length(m + 40 * 16, 0) - 1.25f) < 1e-3f && std::fabs(axis_length(m + 40 * 16, 1) - 2.5f) < 1e-3f);  // an arm
            assert(as_the_game_has_it(world));
        }
    // the height is of the whole body: every place 1.25 times as far from the feet as without it
    const std::vector<float> tall(barber.matrices(), barber.matrices() + kJ * 16);
    assert(show(kMod, 1, rows) == KILN_OK);
    update(barber), update(bag);
    for (uint32_t j = 0; j < kJ; ++j)
        for (uint32_t i = 12; i < 15; ++i) assert(std::fabs(tall[j * 16 + i] - 1.25f * barber.matrices()[j * 16 + i]) < 1e-4f);
    // the same sizes on a character in the world: the same matrices
    size(1000, rows);
    steps(3);
    update(barber), update(bag);
    assert(same(barber.matrices(), g_game->matrices_of(world.pose), kJ * 16) && same(bag.matrices(), g_game->matrices_of(world.pose), kJ * 16));
    assert(as_the_game_has_it(*g_game->find(1001)));
    assert(g_layer->proportions(kMod, 1000, nullptr, 0, 0) == KILN_OK);
    steps(5);
    assert(as_the_game_has_it(world) && g_subs.size() == 3 && g_link);  // the layer in the world goes, this one stays

    // not the game's own preview (UiCharacterPreview shows others), and one the game empties
    update(barber, kFromKiln);
    assert(as_the_game_has_it(barber.figure));
    bag.options[at_of("preview/options.valid")] = 0;
    update(bag);
    assert(as_the_game_has_it(bag.figure));
    bag.options[at_of("preview/options.valid")] = 1;

    // a slider that moves; and the figure the game made anew (another body type) has another pose
    for (float thick : {1.4f, 0.8f, 3.f}) {
        assert(show(kMod, 1, {{40, 0, 1, thick}}) == KILN_OK);
        update(barber);
        assert(std::fabs(axis_length(barber.matrices() + 40 * 16, 1) - thick) < 1e-3f);
    }
    const uint32_t before = barber.figure.pose;
    barber.figure.pose = g_game->make({});
    put(barber.object.data() + at_of("preview/figure.pose"), barber.figure.pose);
    update(barber);
    assert(std::fabs(axis_length(barber.matrices() + 40 * 16, 1) - 3) < 1e-3f);
    steps(1);
    assert(std::fabs(axis_length(g_game->matrices_of(before) + 40 * 16, 1) - 1) < 1e-3f);

    // lengths alone need no link after the matrices; back to normal takes everything out
    assert(show(kMod, 1, {{3, 0, 1.2f, 1}}) == KILN_OK && !g_link && g_subs.size() == 3);
    update(barber);
    assert(std::fabs(barber.figure.finished[4 * 12 + 4] - 0.42f * 1.2f) < 1e-5f && std::fabs(axis_length(barber.matrices() + 40 * 16, 1) - 1) < 1e-3f);
    assert(show(kMod, 1, {{3, 0, 1, 1}}) == KILN_OK && nothing_in_the_game());
    update(barber), update(bag);
    assert(as_the_game_has_it(barber.figure) && same(barber.matrices(), plain.data(), kJ * 16));

    // whoever set it last has it; one that stops takes only its own along
    assert(show(kMod, 1.1f, {}) == KILN_OK && show(kOther, 1.5f, {}) == KILN_OK);
    kbl::layer_retire(kMod);
    update(barber);
    assert(std::fabs(barber.height_of(17) - 1.5f * plain[17 * 16 + 13]) < 1e-3f);
    kbl::layer_retire(kOther);
    assert(nothing_in_the_game());
    update(barber);
    assert(same(barber.matrices(), plain.data(), kJ * 16));

    // nothing that is no size; what was there stays
    assert(show(kThird, 1.5f, {}) == KILN_OK);
    for (float bad : {0.f, -1.f, NAN, INFINITY}) assert(show(kThird, bad, {}) == KILN_ERR_INVALID_ARGUMENT);
    assert(show(0, 1.1f, {}) == KILN_ERR_INVALID_ARGUMENT && show(kThird, 1, {{3, 0, NAN, 1}}) == KILN_ERR_INVALID_ARGUMENT);
    assert(g_layer->preview(kThird, 1, rows.data(), 1, 4) == KILN_ERR_INVALID_ARGUMENT);
    update(barber);
    assert(std::fabs(barber.height_of(17) - 1.5f * plain[17 * 16 + 13]) < 1e-3f && said("faulted") == 0);
    stop();  // with a shape still set
    update(barber);
    assert(as_the_game_has_it(barber.figure));
}

void figure_identity() {
    start(1);
    Preview p(true);
    assert(show(kMod, 1.5f, {{40, 0, 1, 2}}) == KILN_OK);
    update(p);
    assert(std::fabs(axis_length(p.matrices() + 40 * 16, 1) - 3) < 1e-3f);
    // The same preview, pose handle, caller and even an identical outfit, but a different subject.
    update(p, kFromTheGame, nullptr, kJournal);
    assert(as_the_game_has_it(p.figure) && std::fabs(axis_length(p.matrices() + 40 * 16, 1) - 1) < 1e-3f);
    g_editor_state.mode = KILN_CHAR_EDITOR_MODE_CREATOR;
    g_editor_state.slot = 4;
    update(p, kFromTheGame, nullptr, kSelection, 4);
    assert(std::fabs(axis_length(p.matrices() + 40 * 16, 1) - 3) < 1e-3f);
    update(p, kFromTheGame, nullptr, kSelection, 5);
    assert(as_the_game_has_it(p.figure) && std::fabs(axis_length(p.matrices() + 40 * 16, 1) - 1) < 1e-3f);
    g_editor_state.mode = KILN_CHAR_EDITOR_MODE_BARBER;
    update(p, kFromTheGame, nullptr, kBarber);
    assert(std::fabs(axis_length(p.matrices() + 40 * 16, 1) - 3) < 1e-3f);
    update(p);
    assert(as_the_game_has_it(p.figure));
    // A call under way as the screen closed must not borrow the newly opened screen's layer.
    produce(p, kBarber);
    around(p, KILN_GF_PHASE_BEFORE, kFromTheGame);
    assert(show(kMod, 1, {}) == KILN_OK && nothing_in_the_game());
    assert(show(kOther, 2, {}) == KILN_OK);
    evaluate(p.figure, true);
    assert(as_the_game_has_it(p.figure));
    around(p, KILN_GF_PHASE_AFTER, kFromTheGame);
    stop();
}

void figure_clear() {
    start(1);
    Preview p(true);
    assert(show(kMod, 1.5f, {}) == KILN_OK && show(kOther, 2, {}) == KILN_OK);
    assert(show(kMod, 1, {}) == KILN_OK);
    update(p);
    assert(!as_the_game_has_it(p.figure));
    assert(show(kOther, 1, {}) == KILN_OK && nothing_in_the_game());
    stop();
}

// A slider and the game's drawing on threads of their own.
void figure_threads() {
    start(1);
    Preview p(true);
    std::atomic<bool> end{false};
    std::thread slider([&] {
        for (uint32_t i = 0; !end; ++i) {
            const float f = 1 + 0.01f * static_cast<float>(i % 50);
            assert(show(kMod, i % 7 ? f : 1, i % 5 ? std::vector<KilnBoneSizeRow>{{40, 0, f, f}} : std::vector<KilnBoneSizeRow>{}) == KILN_OK);
        }
    });
    int drawn = 0;
    for (const auto until = kbr::Clock::now() + std::chrono::seconds(3); kbr::Clock::now() < until; ++drawn) update(p);
    end = true;
    slider.join();
    assert(show(kMod, 1.5f, {{40, 0, 1, 2}}) == KILN_OK);
    update(p);
    assert(drawn > 50 && std::fabs(axis_length(p.matrices() + 40 * 16, 1) - 3) < 1e-3f && said("faulted") == 0);
    stop();
}

// The mark belongs to both links. Exercise the real prefix, Update, pose tap and matrix continuation together.
void parts_threads() {
    start(1);
    kpp::parts_ready(&g_api, kSelf, &g_caps,
                     {nullptr, nullptr, [](uint32_t, const void*) { return 0u; }, nullptr}, nullptr);
    assert(g_rows.at("visuals.preview_parts") == KILN_CAP_AVAILABLE);
    Preview p(true);
    const KilnVisualsFigure parts{sizeof parts, KILN_VISUALS_FIGURE_OWN, KILN_VISUALS_FIGURE_ROWS, 12, 12, 0, 0, 0, nullptr};
    const auto set = [&](bool on) { assert(kpp::figure(kOther, on ? &parts : nullptr, nullptr) == KILN_OK); };
    set(true);
    update(p);
    assert(g_subs.size() == 5 && kpl::draws == 1 && as_the_game_has_it(p.figure));
    assert(show(kMod, 1.5f, {{40, 0, 1, 2}}) == KILN_OK && g_subs.size() == 7);
    update(p);
    assert(kpl::draws == 2 && std::fabs(axis_length(p.matrices() + 40 * 16, 1) - 3) < 1e-3f);
    assert(show(kMod, 1, {}) == KILN_OK);
    around(p, KILN_GF_PHASE_BEFORE, kFromTheGame);
    around(p, KILN_GF_PHASE_AFTER, kFromTheGame);
    assert(kpl::draws == 3);  // cached mark survived the shape leaving
    assert(show(kMod, 1.5f, {{40, 0, 1, 2}}) == KILN_OK);
    set(false);
    around(p, KILN_GF_PHASE_BEFORE, kFromTheGame);
    evaluate(p.figure, true);
    around(p, KILN_GF_PHASE_AFTER, kFromTheGame);
    assert(!as_the_game_has_it(p.figure));  // cached mark survived the parts leaving
    set(false);
    assert(show(kMod, 1, {}) == KILN_OK && nothing_in_the_game());
    assert(show(kMod, 1.5f, {}) == KILN_OK);
    around(p, KILN_GF_PHASE_BEFORE, kFromTheGame);
    evaluate(p.figure, true);
    around(p, KILN_GF_PHASE_AFTER, kFromTheGame);
    assert(as_the_game_has_it(p.figure));  // both left, cached mark expired

    std::atomic<bool> end{false};
    std::thread ui([&] {
        for (unsigned i = 0; !end; ++i) set(i % 5 != 0);
    });
    std::thread slider([&] {
        for (unsigned i = 0; !end; ++i) {
            if (i % 7) assert(show(kMod, 1.2f, {{40, 0, 1, 1.1f}}) == KILN_OK);
            else assert(show(kMod, 1, {}) == KILN_OK);
        }
    });
    int frames = 0;
    for (const auto until = kbr::Clock::now() + std::chrono::seconds(3); kbr::Clock::now() < until; ++frames) {
        update(p);
        if (frames % 11 == 0) kpp::parts_retire(kOther);
    }
    end = true;
    ui.join();
    slider.join();
    set(true);
    update(p);
    const int before = kpl::draws;
    std::thread unload([] { kpp::parts_unload(); });
    update(p);
    unload.join();
    update(p);
    assert(frames > 50 && before > 3 && kpl::draws <= before + 1 && !said("faulted"));
    stop();
}

// What a step costs. The game's own part (evaluate, submit, matrices) is measured once without the services and taken off.
double microseconds_a_step(int n, const std::function<void()>& before = {}) {
    std::vector<double> times;
    for (int i = 0; i < n; ++i) {
        if (before) before();
        const auto t = kbr::Clock::now();
        step();
        times.push_back(std::chrono::duration<double, std::micro>(kbr::Clock::now() - t).count());
    }
    std::nth_element(times.begin(), times.begin() + n / 2, times.end());
    return times[static_cast<size_t>(n / 2)];
}
void bench() {
    start(40);
    steps(200);
    const double nobody = microseconds_a_step(3000);
    KilnTickInfo tick{};
    const auto t = kbr::Clock::now();
    for (int i = 0; i < 1000000; ++i) tick.step = g_step, g_pre(&tick, nullptr);
    const double idle = std::chrono::duration<double, std::nano>(kbr::Clock::now() - t).count() / 1e6;
    std::printf("bench: the made-up game alone, 40 characters: %.1f us a step; the services' whole part of it with 0 users: %.1f ns a step\n",
                nobody, idle);
    const auto say = [&](const char* what) {
        steps(300);
        std::printf("bench: %-86s +%.1f us a step\n", what, microseconds_a_step(3000) - nobody);
    };
    std::vector<uint16_t> all;
    for (uint16_t j = 1; j < kJ + 3; ++j) all.push_back(j);
    give_set(kMod, 1, set_file(1, 9, 17, 3), "mymod:line");
    give_clip(kMod, 2, clip_file(9, all, 90), "mymod:wave");
    for (uint32_t i = 0; i < 40; ++i) size(1000 + i, {{17, 0, 1.1f, 1.1f}, {40, 0, 1, 1.2f}});
    say("40 with another head and arms");
    std::vector<KilnBoneSizeRow> body;
    for (uint16_t j = 1; j < kJ; ++j) body.push_back({j, 0, 1.1f, 1.1f});
    for (uint32_t i = 0; i < 40; ++i) size(1000 + i, body);
    say("40 with every bone of another size (hips and what they sit on looked up)");
    for (uint32_t i = 0; i < 3; ++i) play(kMod, 1000 + i, 2, NAN, kbr::clock_ms());
    say("... and 3 of them play a clip of all 104 bones");
    for (uint32_t i = 0; i < 40; ++i) g_parts.push_back({1000 + i, 1});
    say("... and all 40 wear a part on a mod's bones");
    for (uint32_t i = 0; i < 40; ++i) play(kMod, 1000 + i, 2, NAN, kbr::clock_ms());
    say("... and all 40 play the clip");
    std::printf("bench: left waiting for a later step: %s\n", said("time for") ? "yes" : "no");
    stop();
}

}  // namespace

int main(int argc, char** argv) {
    assert(argc == 2);
    std::setvbuf(stdout, nullptr, _IOLBF, 0);
    const std::string_view what = argv[1];
    if (what.starts_with("fault_layer_")) fault(argv[1] + 12, true);
    else if (what.starts_with("fault_")) fault(argv[1] + 6, false);
    else {
        const std::map<std::string_view, void (*)()> all = {{"unused", &unused},
                                                            {"drawn", &drawn},
                                                            {"hips", &hips},
                                                            {"lengths", &lengths},
                                                            {"lengths_rejected", &lengths_rejected},
                                                            {"lengths_wrong_pass", &lengths_wrong_pass},
                                                            {"lengths_unreached", &lengths_unreached},
                                                            {"lengths_unavailable", &lengths_unavailable},
                                                            {"stopped", &stopped},
                                                            {"crowd", &crowd},
                                                            {"late", &late},
                                                            {"many", &many},
                                                            {"refused", &refused},
                                                            {"threads", &threads},
                                                            {"figure", &figure},
                                                            {"figure_identity", &figure_identity},
                                                            {"figure_clear", &figure_clear},
                                                            {"figure_threads", &figure_threads},
                                                            {"parts_threads", &parts_threads},
                                                            {"bench", &bench}};
        all.at(what)();
    }
    std::printf("bone_service_test %s: PASS\n", argv[1]);
}
