// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Greeneye0 (The Worst Map Mod 1.5.0, terrain focus and level projection)
// gate: binder localCamera (the game client's camera as it was drawn and kiln.camera's local render transaction: the
// client-owned kind localCamera's views and its LOCAL_VISUAL leases, schema/registry/localCamera.json; DESIGN 8.1 G15)
// kiln.camera on a game client: local.h says what it is. This file is the glue to the game (sigdb, kiln.hooks, kiln.client,
// kiln.types, GetComponent, the client world's lifecycle, guarded memory); the logic it drives is in capture.cpp,
// sampler.cpp and render_tx.cpp.
#include "local.h"

#include <atomic>
#include <chrono>
#include <cstdarg>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <memory>
#include <string>
#include <string_view>

#ifdef _WIN32
#include <windows.h>
#endif

#include "../../core/src/client_aim_internal.h"
#include "game_functions/camera.g.h"
#include "game_functions/render.g.h"
#include "level_view.h"
#include "game_functions/world.g.h"
#include "render_tx.h"
#include "sampler.h"
#include "services/kiln_caps.h"
#include "services/kiln_client.h"
#include "services/kiln_types.h"
#include "snapshot.h"
#include "state.h"
#include "voxel_source.h"
#include "../world/flight_lead_view.h"

namespace kcam {
namespace gf = kiln::gate::functions;

namespace {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
Core* g_core = nullptr;
bool g_snapshot = false;  // camera.rendered_snapshot is served

KilnStr str(const char* s) { return KilnStr{s, std::strlen(s)}; }

void logf(int32_t level, const char* fmt, ...) {
    char text[512];
    va_list v;
    va_start(v, fmt);
    const int n = std::vsnprintf(text, sizeof text, fmt, v);
    va_end(v);
    if (n > 0) g_api->log(g_owner, level, KilnStr{text, static_cast<size_t>(n < static_cast<int>(sizeof text) ? n : static_cast<int>(sizeof text) - 1)});
}

// MSVC's steady_clock is QueryPerformanceCounter: the counter managed Kiln.Camera's Stopwatch reads too.
struct SteadyClock : Clock {
    int64_t now_ns() const override {
        return static_cast<int64_t>(std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());
    }
};

// No frame here holds an object with a destructor, as __try requires.
bool guarded_copy(void* dst, const void* src, size_t n) {
#ifdef _WIN32
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
#else
    std::memcpy(dst, src, n);
    return true;
#endif
}

struct GameMem : RendererMem {
    bool copy_in(uintptr_t a, void* dst, size_t n) override { return a && guarded_copy(dst, reinterpret_cast<const void*>(a), n); }
    bool copy_out(uintptr_t a, const void* src, size_t n) override { return a && guarded_copy(reinterpret_cast<void*>(a), src, n); }
};

SteadyClock g_clock;
GameMem g_mem;
Frames g_frames(&g_clock);

// ---- the client sampler's source: the game's GetComponent with the client world -------------------------------------------

constexpr uint32_t kRenderTransform = 0x3b8476dd;  // keen::ecs::RenderTransform (FNV-1a-32 of the qualified name)
constexpr uint32_t kRenderTransformSize = 176;

struct ComponentSlice {
    const void* data;
    uint64_t size;
};

// 1: copied, 0: the entity has none, -1: a fault or another size than the checked one. No object with a destructor here.
int guarded_component(uintptr_t world, uint32_t entity, void* out, uint32_t want) {
#ifdef _WIN32
    __try {
        ComponentSlice s{nullptr, 0};
        if (!gf::world::getComponent::call(g_owner, &s, reinterpret_cast<void*>(world), kRenderTransform, entity).ok())
            return -1;
        if (!s.data) return 0;
        if (s.size != kRenderTransformSize) return -1;
        std::memcpy(out, s.data, want);
        return 1;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
#else
    ComponentSlice s{nullptr, 0};
    if (!gf::world::getComponent::call(g_owner, &s, reinterpret_cast<void*>(world), kRenderTransform, entity).ok())
        return -1;
    if (!s.data) return 0;
    if (s.size != kRenderTransformSize) return -1;
    std::memcpy(out, s.data, want);
    return 1;
#endif
}

// kiln-world leans the mount a player rides ahead of the server (services/world/flight_lead.cpp). The camera follows the
// server's flight: its horizon, its lag and what it reads from a turn know nothing of that lean.
const kw::flight_lead::Table* g_lead = nullptr;

struct GameSource : SampleSource {
    bool enabled = false;
    // Main thread, either in client Pre or synchronously in on_fov_selected after ClientWorld::Update / SimStep finishes all
    // world jobs: the world pointer is read here, never kept.
    Read read(uint32_t entity, EnginePose* out) override {
        if (!enabled || !g_frames.epoch()) return Read::Absent;
        const uintptr_t world = g_api->world(KILN_WORLD_CLIENT);
        if (!world) return Read::Absent;
        uint8_t raw[kPoseBytes] = {};
        const int rc = guarded_component(world, entity, raw, kPoseValueBytes);  // the current WorldTransform at +0
        if (rc < 0) return Read::Fault;
        if (rc == 0) return Read::Absent;
        if (g_lead) {
            kw::flight_lead::Pose drawn;  // the WorldTransform's first 40 bytes: position and orientation
            std::memcpy(&drawn, raw, sizeof drawn);
            if (g_lead->without(entity, &drawn)) std::memcpy(raw, &drawn, sizeof drawn);
        }
        std::memcpy(out, raw, sizeof *out);
        return Read::Ok;
    }
};

const KilnClientApi* g_client = nullptr;

struct ClientWorld : LocalWorld {
    uint32_t local_player() override {
        KilnClientState st{};
        st.size = sizeof st;
        if (!g_client || g_client->state(&st) != KILN_OK || !(st.flags & KILN_CLIENT_LOCAL_PLAYER)) return 0;
        return st.local_player;
    }
};

GameSource g_source;
SampleBoard g_board;
Sampler g_sampler(&g_source, &g_board, &g_clock);
ClientWorld g_world;
std::unique_ptr<LocalBackend> g_backend;
std::atomic<uint64_t> g_last_step{0};
bool g_sampling = false;    // GetComponent, kiln.client and RenderTransform's layout are there (a follow profile's target)
uint64_t g_serving = 0;     // the local bits the hooks and the sampler allow in a healthy world

// Why each client bit is off from the start (index: the bit's position, 1..5 and 8..14), for its row.
struct Why {
    uint32_t reason = 0;
    std::string text;
};
constexpr int kWhys = 15;
Why g_why[kWhys];
int bit_index(uint64_t bit) {
    for (int i = 1; i < kWhys; ++i)
        if (bit == (uint64_t(1) << i)) return i;
    return 0;
}
// The first reason a bit gets is the one its row shows.
void why_off(uint64_t bits, uint32_t reason, const std::string& text) {
    for (int i = 1; i < kWhys; ++i)
        if ((bits >> i & 1) && !g_why[i].reason) g_why[i] = Why{reason, text};
}
// LOCAL_AIM writes through the same selection and capture (a pose is carried only once a frame confirmed it) and then
// kiln.client's input observation (kiln.internal.client.aim).
constexpr uint64_t kWriteBits = KILN_CAMERA_CAP_LOCAL_POSE | KILN_CAMERA_CAP_LOCAL_FOV | KILN_CAMERA_CAP_LOCAL_PROFILE | KILN_CAMERA_CAP_LOCAL_SHAKE |
                                KILN_CAMERA_CAP_LOCAL_AIM | KILN_CAMERA_CAP_LOCAL_CLOSER | KILN_CAMERA_CAP_LOCAL_MOTION | KILN_CAMERA_CAP_LOCAL_KICK |
                                KILN_CAMERA_CAP_LOCAL_TILT | KILN_CAMERA_CAP_LOCAL_CUT | KILN_CAMERA_CAP_LOCAL_DETAIL;
// Only follow profiles need a sample. Terrain detail can use the game's focus when none is available.
constexpr uint64_t kSampledBits = KILN_CAMERA_CAP_LOCAL_PROFILE | KILN_CAMERA_CAP_LOCAL_CLOSER | KILN_CAMERA_CAP_LOCAL_MOTION | KILN_CAMERA_CAP_LOCAL_TILT;
constexpr uint64_t kClientBits = kWriteBits | KILN_CAMERA_CAP_RENDERED_SNAPSHOT;

// keen::ecs::RenderTransform as kiln.types reflects it: 176 bytes, a 56-byte WorldTransform `transform` at +0 with the
// position (three s64) at +0, the orientation at +24 and the scale at +40. The sampler copies those 52 bytes only.
std::string_view sv(KilnStr s) { return s.ptr ? std::string_view(s.ptr, s.len) : std::string_view(); }
bool type_info(const KilnTypesApi* t, const KilnType* type, KilnTypeInfo* out) {
    *out = KilnTypeInfo{};
    out->size = sizeof *out;
    return type && t->type_info(type, out) == KILN_OK;
}
const KilnType* unwrap(const KilnTypesApi* t, const KilnType* type) {
    for (int i = 0; type && i < 8; ++i) {
        KilnTypeInfo ti{};
        if (!type_info(t, type, &ti) || ti.kind != KILN_TYPE_TYPEDEF || !ti.inner) return type;
        type = ti.inner;
    }
    return type;
}
bool field_at(const KilnTypesApi* t, const KilnType* type, std::string_view name, uint64_t offset, uint32_t size, const KilnType** ftype) {
    for (int depth = 0; type && depth < 16; ++depth) {
        type = unwrap(t, type);
        KilnTypeInfo ti{};
        if (!type_info(t, type, &ti)) return false;
        for (uint32_t i = 0; i < ti.field_count; ++i) {
            KilnTypeField f{};
            if (t->type_field(type, i, &f) != KILN_OK || sv(f.name) != name) continue;
            KilnTypeInfo fi{};
            if (f.offset != offset || !type_info(t, unwrap(t, f.type), &fi) || fi.type_size != size) return false;
            if (ftype) *ftype = f.type;
            return true;
        }
        if (ti.kind != KILN_TYPE_STRUCT) return false;
        type = ti.inner;
    }
    return false;
}
bool render_transform_layout(std::string* why) {
    const auto* t = static_cast<const KilnTypesApi*>(g_api->service(str(KILN_TYPES_SERVICE), KILN_TYPES_VERSION));
    if (!t || t->header.size < offsetof(KilnTypesApi, type_field) + sizeof(void*) || !t->type_by_hash || !t->type_info || !t->type_field)
        return *why = "kiln.types (the game's reflection) is not loaded", false;
    const KilnType* rt = t->type_by_hash(kRenderTransform);
    KilnTypeInfo ti{};
    if (!type_info(t, rt, &ti) || sv(ti.qualified_name) != "keen::ecs::RenderTransform" || ti.type_size != kRenderTransformSize)
        return *why = "keen::ecs::RenderTransform is not the reflected 176-byte type", false;
    const KilnType* wt = nullptr;
    if (!field_at(t, rt, "transform", 0, 56, &wt)) return *why = "RenderTransform has no 56-byte WorldTransform at +0", false;
    if (!field_at(t, wt, "position", 0, 24, nullptr) || !field_at(t, wt, "orientation", 24, 16, nullptr) || !field_at(t, wt, "scale", 40, 12, nullptr))
        return *why = "WorldTransform's position, orientation and scale moved", false;
    return true;
}

// ---- the local level view ------------------------------------------------------------------------------------------------
// The sole named primary caller owns the input. An inner render.view link
// suspends the borrow around every nested view, even of the very same scene.
namespace levels {
namespace render = gf::render;
using Primary = render::primaryFrame::call_primaryView;
using ProjectionCall = render::sceneDraw::call_sceneProjection;
using ViewFn = void* (*)(void*, void*, void*, void*, void*);
using ProjectFn = void (*)(void*, const void*);
using MeshFn = void* (*)(void*, const void*, void*, uint64_t);
using BrickFn = void* (*)(void*, void*, void*);
struct Link {
    KilnHandle handle{};
    void* next{};
    template<class T> T original() const { return reinterpret_cast<T>(next); }
};
Link primary, view, projection, mesher, brick;
int64_t scene_offset{}, view_state_offset{}, features_offset{};
// kiln-game-value: sigdb qualified/render.primary_frame checks the primary input at +56.
constexpr size_t view_offset = 56, view_bytes = offsetof(kphoto::View, kind) + 1;

// The view lives for the synchronous draw. Compare the entire word on both
// transitions so a concurrent or nested writer keeps its own result.
bool replace_word(uint32_t* word, uint32_t expected, uint32_t desired) {
#ifdef _WIN32
    __try {
        return uint32_t(InterlockedCompareExchange(reinterpret_cast<volatile LONG*>(word), LONG(desired), LONG(expected))) == expected;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
#else
    return std::atomic_ref<uint32_t>(*word).compare_exchange_strong(expected, desired);
#endif
}

struct Visibility {
    uint32_t* word{};
    uint32_t saved{};
    bool changed{};

    void locate(void* scene) {
        uintptr_t state{};
        if (features_offset && guarded_copy(&state, static_cast<uint8_t*>(scene) + view_state_offset, sizeof state) &&
            state && !(state % alignof(uintptr_t)))
            word = reinterpret_cast<uint32_t*>(state + features_offset);
    }
    void take() {
        if (word && guarded_copy(&saved, word, sizeof saved) && (saved & 1u))
            changed = replace_word(word, saved, saved & ~1u);
    }
    bool restore() {
        if (!changed) return false;
        changed = false;
        return replace_word(word, saved & ~1u, saved);
    }
    void resume() { changed = replace_word(word, saved, saved & ~1u); }
};

struct Visit {
    void *result{}, *scene{}, *context{}, *input{}, *target{};
    Frames::Level settings{};
    kphoto::Pin pin{};
    kphoto::Draw draw{};
    bool entered{}, projected{}, mesh_seen{}, brick_seen{};
    float pass_near{};
    Visibility visibility{};

    bool live() const {
        return pin.plan == g_frames.level_gen() && pin.session == g_frames.epoch() &&
               draw.selection == g_frames.latest_selection();
    }
    uint8_t* eye() const { return static_cast<uint8_t*>(input) + view_offset; }
    bool unchanged() const {
        kphoto::View now{}, expected = draw.view;
        if (pass_near) expected.near_plane = pass_near;
        return guarded_copy(&now, eye(), view_bytes) && !std::memcmp(&now, &expected, view_bytes);
    }
};
thread_local Visit *named{}, *inside{};
std::atomic<uint64_t> slope_warning{};
std::atomic<bool> cut_used{};

void* primary_view(void* result, void* scene, void* context, void* input, void* target) {
    const auto next = primary.original<ViewFn>();
    const auto gen = g_frames.level_gen();
    if (!gen || named || !input || !scene || !context || !target || !result) return next(result, scene, context, input, target);
    Visit v{result, scene, context, input, target};
    uintptr_t renderer{};
    void* own_scene{};
    if (!g_frames.level_for_draw(gen, renderer, v.pin, v.settings) ||
        !g_mem.copy_in(renderer + scene_offset, &own_scene, sizeof own_scene) || scene != own_scene ||
        !guarded_copy(&v.draw.view, v.eye(), view_bytes) ||
        !g_frames.selected_photo(Renderer(g_mem, g_frames.layout(), renderer), v.pin, v.draw))
        return next(result, scene, context, input, target);
    if (v.draw.cut.enabled && std::hypot(v.draw.cut.rise_x, v.draw.cut.rise_z) > .5f)
        slope_warning.store(v.settings.lease, std::memory_order_relaxed);
    named = &v;
    void* answer{};
#ifdef _WIN32
    __try {
        answer = next(result, scene, context, input, target);
    } __finally {
        named = nullptr;
    }
#else
    try { answer = next(result, scene, context, input, target); }
    catch (...) { named = nullptr; throw; }
    named = nullptr;
#endif
    if (answer == result && v.entered && (!v.draw.cut.enabled || v.projected) && v.live() && v.unchanged())
        g_frames.level_drawn(v.draw.selection);
    return answer;
}

void leave(Visit* v, Visit* parent, bool paused) {
    inside = parent;
    if (v) {
        v->visibility.restore();
        if (v->pass_near) {
            float now{};
            auto* number = v->eye() + offsetof(kphoto::View, near_plane);
            if (guarded_copy(&now, number, sizeof now) && now == v->pass_near)
                guarded_copy(number, &v->draw.view.near_plane, sizeof now);
            v->pass_near = 0;
        }
    }
    if (paused && parent->live() && parent->unchanged()) parent->visibility.resume();
}

void* inner(void* result, void* scene, void* context, void* input, void* target) {
    const auto next = view.original<ViewFn>();
    auto* v = named;
    if (!v) return next(result, scene, context, input, target);
    auto* parent = inside;
    const bool ours = !v->entered && result == v->result && scene == v->scene && context == v->context &&
                      input == v->input && target == v->target && v->live() && v->unchanged();
    inside = ours ? v : nullptr;
    if (ours) {
        v->entered = true;
        if (v->draw.cut.enabled) v->visibility.locate(scene);
    }
    const bool paused = parent && parent->visibility.restore();
    void* answer{};
#ifdef _WIN32
    __try {
        answer = next(result, scene, context, input, target);
    } __finally {
        leave(ours ? v : nullptr, parent, paused);
    }
#else
    try { answer = next(result, scene, context, input, target); }
    catch (...) { leave(ours ? v : nullptr, parent, paused); throw; }
    leave(ours ? v : nullptr, parent, paused);
#endif
    return answer;
}

// Only the primary scene's own perspective call. Other projections (including
// shadows) keep their descriptions. Pass the untouched argument straight on.
void project(void* output, const void* description) {
    const auto next = projection.original<ProjectFn>();
    auto* v = inside;
    level::Perspective p;
    if (!v || !v->draw.cut.enabled || v->projected || !output || !description || !v->live() ||
        !guarded_copy(&p, description, offsetof(level::Perspective, reverse) + 1) ||
        !level::same_lens(p, v->draw.view) || !v->unchanged()) {
#if defined(__clang__)
        [[clang::musttail]]
#endif
        return next(output, description);
    }
    level::Projection built{};
    if (!level::project(p, v->draw.view, v->draw.cut, built)) {
        v->projected = level::plane(v->draw.view, v->draw.cut).above <= 1;
        return next(output, description);
    }
    v->projected = true;
    next(output, &built.description);
    float matrix[16];
    // The scene builds the pass constants from its stack input AFTER this
    // call. Keep the selected lens, the descriptor and FrameReady untouched.
    if (!guarded_copy(matrix, output, sizeof matrix) || !level::matches(built, matrix) ||
        !v->unchanged() || !v->live() ||
        !guarded_copy(v->eye() + offsetof(kphoto::View, near_plane), &built.near_value, sizeof(float))) {
        v->projected = false;
        return;
    }
    v->pass_near = built.near_value;
    // The bit-zero test follows projection. No change for a failed
    // projection, a foreign lens, or an eye on or under the threshold.
    v->visibility.take();
    cut_used.store(true, std::memory_order_relaxed);
}

std::atomic<uint64_t> distant_warning{}, radius_warning{};
void* mesh(void* object, const void* focus, void* parameters, uint64_t last) {
    const auto next = mesher.original<MeshFn>();
    auto* v = inside;
    if (!v || !v->settings.detail || v->mesh_seen || !focus || !parameters || !v->live() || !v->unchanged())
        return next(object, focus, parameters, last);
    alignas(16) int64_t from[3];
    alignas(16) level::Parameters copy;
    if (!guarded_copy(from, focus, sizeof from) || !guarded_copy(&copy, parameters, sizeof copy))
        return next(object, focus, parameters, last);
    v->mesh_seen = true;
    const auto& setting = v->settings;
    double distance2 = setting.player_distance2;
    if (distance2 < 0) {
        distance2 = 0;
        for (int i = 0; i < 3; ++i) {
            const double delta = fixed_to_metres(from[i]) - fixed_to_metres(setting.centre[i]);
            distance2 += delta * delta;
        }
    }
    // One fixed outer envelope when away, with a dead band at the edge
    // so that small pans cannot repeatedly invalidate the perimeter.
    static thread_local uint64_t remote_lease{};
    const bool remote = distance2 > (remote_lease == setting.lease ? 64*64 : 80*80);
    remote_lease = remote ? setting.lease : 0;
    if (distance2 > 400*400) distant_warning.store(setting.lease);
    if (setting.radius > 120) radius_warning.store(setting.lease);
    if (level::raise_radii(copy, setting.radius, remote)) parameters = &copy;
    alignas(16) int64_t centre[3];
    std::memcpy(centre, setting.centre, sizeof centre);
    return next(object, centre, parameters, last);
}

void* bricks(void* object, void* tree, void* focus) {
    const auto next = brick.original<BrickFn>();
    auto* v = inside;
    if (!v || !v->settings.detail || v->brick_seen || !focus || !v->live() || !v->unchanged()) return next(object, tree, focus);
    // kiln-game-value: record render.primary_frame (27410447). render.brickFocus takes a 96-byte stack record, with
    // a fixed position first and the caller's last pointer at byte 88.
    alignas(16) uint8_t copy[96];
    if (!guarded_copy(copy, focus, sizeof copy)) return next(object, tree, focus);
    v->brick_seen = true;
    std::memcpy(copy, v->settings.centre, sizeof v->settings.centre);
    return next(object, tree, copy);
}

void warnings() {
    static bool told{};
    if (!told && cut_used.load(std::memory_order_relaxed)) {
        if (const char* note = local_cut_note(); *note) logf(KILN_LOG_WARN, "camera: %s", note);
        told = true;
    }
    static uint64_t far_lease{}, large_lease{}, steep_lease{};
    if (const auto id = slope_warning.load(std::memory_order_relaxed); id && id != steep_lease) {
        steep_lease = id;
        logf(KILN_LOG_WARN, "camera: a cut slope over 0.5 m per metre can hide part of a room.");
    }
    if (const auto id = distant_warning.load(); id && id != far_lease) {
        far_lease = id;
        logf(KILN_LOG_WARN, "camera: the terrain detail centre is over 400 m from the player or terrain focus. The room may be outside loaded terrain.");
    }
    if (const auto id = radius_warning.load(); id && id != large_lease) {
        large_lease = id;
        logf(KILN_LOG_WARN, "camera: a terrain detail radius over 120 m can slow the game.");
    }
}

uint64_t available() {
    const auto* api = gf::bound();
    if (!api || api->header.size < offsetof(KilnGateFunctionsApi, find_call) + sizeof api->find_call ||
        !api->find_call || !api->wrap_call || !api->wrap || !api->unsubscribe || !g_api->feature ||
        !g_api->feature(str("qualified/render.primary_frame")) || !render::view::is_resolved() ||
        g_api->constant(str("stages/client.scene"), &scene_offset) != KILN_OK || scene_offset <= 0 ||
        scene_offset >= (1 << 24) || scene_offset % 8) return 0;
    const auto found = [&](const char* name) {
        KilnGameCallPointInfo info{};
        info.size = sizeof info;
        return api->find_call(str(name), &info) == KILN_OK && info.available;
    };
    if (!found(Primary::kName)) return 0;
    uint64_t bits{};
    if (found(ProjectionCall::kName)) {
        bits |= KILN_CAMERA_CAP_LOCAL_CUT;
        int64_t offset{};
        if (g_api->constant(str("stages/scene.view"), &view_state_offset) == KILN_OK &&
            view_state_offset > 0 && view_state_offset < (1 << 24) && !(view_state_offset % 8) &&
            g_api->constant(str("stages/view.features"), &offset) == KILN_OK &&
            offset > 0 && offset < 128 && !(offset % 4)) features_offset = offset;
    }
    if (render::brickFocus::is_resolved() && render::sceneMesher::is_resolved()) bits |= KILN_CAMERA_CAP_LOCAL_DETAIL;
    return bits;
}

// Admission is serialized by the lease model. Existing hooks on the same
// calls remain in the chain. A partial installation cannot admit a lease.
bool bind(uint32_t parts) {
    const auto* api = gf::bound();
    KilnHookOrder order{};
    order.size = sizeof order;
    order.priority = INT32_MIN;
    const auto add = [&](Link& l, uint32_t id, auto fn) {
        return l.handle || api->wrap(g_owner, id, &order, reinterpret_cast<void*>(fn), &l.next, &l.handle) == KILN_OK;
    };
    if (!primary.handle && Primary::wrap(g_owner, &order, reinterpret_cast<void*>(&primary_view), &primary.next, &primary.handle) != KILN_OK)
        return false;
    if (!add(view, render::view::kStableId, &inner)) return false;
    if ((parts & KILN_CAMERA_CUT_ABOVE) && !projection.handle &&
        ProjectionCall::wrap(g_owner, &order, reinterpret_cast<void*>(&project), &projection.next, &projection.handle) != KILN_OK)
        return false;
    if ((parts & KILN_CAMERA_DETAIL_CENTRE) &&
        (!add(mesher, render::sceneMesher::kStableId, &mesh) || !add(brick, render::brickFocus::kStableId, &bricks))) return false;
    return true;
}
} // namespace levels

// ---- the hooks (main-thread render selection: no author code, no waiting) -------------------------------------------------

// Called synchronously from on_fov_selected (camera/RenderFovSelected) on the main thread, after ClientWorld::Update /
// SimStep has finished all world jobs and Hermite-interpolated RenderTransform for this render frame (including
// ticked == 0 frames where KILN_TICK_PRE is skipped). Invoked only when an active or staged follow profile needs a
// fresh sample in the live client world. Writes into the render path's own SampleSet so SampleBoard stays
// single-writer (local_pre only).
bool refresh_samples(uint32_t epoch, bool want_player, const uint32_t* targets, uint32_t n_targets, SampleSet* out, void*) {
    if (!out || !g_sampling || !epoch) return false;
    if (g_frames.epoch() != epoch) return false;
    if (g_sampler.faulted(epoch)) {
        if (g_backend) g_backend->note_sample_fault(epoch);
        *out = SampleSet{};
        return true;
    }
    const uint32_t player = want_player ? g_world.local_player() : 0;
    g_sampler.sample_into(epoch, g_last_step.load(std::memory_order_acquire), player, targets, n_targets, out);
    if (g_frames.epoch() != epoch) return false;  // world stopped or switched mid-read: discard
    if (g_sampler.faulted(epoch) && g_backend) g_backend->note_sample_fault(epoch);  // until the next world
    return true;
}

// camera.renderFovSelected#fovSelected: renderer (r13), fov (xmm6 low float).
void on_fov_selected(gf::camera::renderFovSelected::tap_fovSelected::ModifyEvent& ev) {
    const Renderer r(g_mem, g_frames.layout(), reinterpret_cast<uintptr_t>(ev.renderer));
    const uint64_t selection = g_frames.select(r);
    if (!selection || !g_backend) return;
    g_backend->on_select(r, selection, &ev.fov);
}

// camera.visualFrameReady#frameReady: renderer (rsi).
void on_frame_ready(const gf::camera::visualFrameReady::tap_frameReady::Event& ev) {
    const Renderer r(g_mem, g_frames.layout(), reinterpret_cast<uintptr_t>(ev.renderer));
    g_frames.capture(r);
}

// ---- the client world -----------------------------------------------------------------------------------------------------

// STARTED on the world's thread before its first Pre; STOPPING on the thread that destroys it.
void KILN_CALL on_world(const KilnWorldEvent* e, void*) {
    if (!e || e->kind != KILN_WORLD_CLIENT) return;
    if (e->event == KILN_WORLD_STARTED) {
        g_last_step.store(0, std::memory_order_release);
        if (!g_lead) {  // kiln-world publishes it in its on_ready, before any world
            const auto* lead = static_cast<const kw::flight_lead::Table*>(g_api->service(str(kw::flight_lead::kService), 1));
            if (lead && lead->header.size >= sizeof *lead && lead->without) g_lead = lead;
        }
        g_sampler.world_started(e->session);
        if (g_backend) g_backend->set_serving(g_serving);  // a new world starts healthy
        g_frames.world_started(e->session, static_cast<uint64_t>(e->world));  // the event's own world, as a number
    } else if (e->event == KILN_WORLD_STOPPING) {
        g_frames.world_stopping();
        g_last_step.store(0, std::memory_order_release);
    }
}

// ---- AimToo's input path ---------------------------------------------------------------------------------------------------------
// kiln.internal.client.aim (core/src/client_aim_internal.h): the pose a confirmed frame showed goes to the local player's
// input camera at kiln.client's one local input observation. Called by the backend with its lock held (client thread,
// or the core's apply for bind()); never on the render path.
const KilnClientAimInternalApi* g_aim_api = nullptr;
struct ClientAim final : AimSink {
    std::atomic<bool> live{true};
    bool available() const override { return live.load(std::memory_order_acquire); }
    void refresh() { live.store(g_aim_api && g_aim_api->ready(nullptr), std::memory_order_release); }
    Status status(uint64_t gen) override {
        KilnClientAimStats s{};
        s.size = sizeof s;
        g_aim_api->stats(&s);
        if (s.size < sizeof s || s.failed_generation == gen) return Status::Failed;
        return s.confirmed_generation == gen ? Status::Confirmed : Status::Pending;
    }
    bool bind(const char** why) override {
        if (!g_aim_api) return *why = "kiln.internal.client.aim is not here", false;
        const KilnResult rc = g_aim_api->bind(why);
        if (rc != KILN_OK) refresh();
        if (rc != KILN_OK) logf(KILN_LOG_WARN, "camera: AimToo: the player's input path is not there: %s", *why ? *why : "");
        return rc == KILN_OK;
    }
    bool publish(uint32_t session, uint64_t gen, const int64_t position[3], const float rotation[4], int64_t valid_until_ns) override {
        if (!g_aim_api) return false;
        KilnClientAimPose p{};
        p.size = sizeof p;
        p.session = session;
        p.generation = gen;
        std::memcpy(p.position, position, sizeof p.position);
        std::memcpy(p.rotation, rotation, sizeof p.rotation);
        p.valid_until_ns = valid_until_ns;
        const KilnResult rc = g_aim_api->publish(&p);
        if (rc != KILN_OK) logf(KILN_LOG_WARN, "camera: AimToo: the player's input refused the shown camera (%d)", static_cast<int>(rc));
        return rc == KILN_OK;
    }
    void clear(uint64_t gen) override {
        if (g_aim_api) g_aim_api->clear(gen);
    }
};
ClientAim g_aim;

bool install_select(uint64_t bits) {
    if (!gf::camera::renderFovSelected::tap_fovSelected::is_resolved()) {
        logf(KILN_LOG_WARN, "camera: camera/RenderFovSelected is not resolved on this game build");
        why_off(bits, KILN_CAP_REASON_SYMBOL_MISSING, "symbol camera/RenderFovSelected: not resolved on this game build");
        return false;
    }
    auto sub = gf::camera::renderFovSelected::tap_fovSelected::modify(g_owner, &on_fov_selected, /*priority=*/-100,
                                                                      /*flags=*/0, "camera/RenderFovSelected");
    if (!sub) {
        logf(KILN_LOG_WARN, "camera: kiln.gate.functions refused the tap at camera/RenderFovSelected (%d)",
             static_cast<int>(sub.status()));
        why_off(bits, KILN_CAP_REASON_FAULTED, "kiln.gate.functions refused the tap at camera/RenderFovSelected");
        return false;
    }
    sub.detach();
    return true;
}

bool install_capture(uint64_t bits) {
    if (!gf::camera::visualFrameReady::tap_frameReady::is_resolved()) {
        logf(KILN_LOG_WARN, "camera: camera/VisualFrameReady is not resolved on this game build");
        why_off(bits, KILN_CAP_REASON_SYMBOL_MISSING, "symbol camera/VisualFrameReady: not resolved on this game build");
        return false;
    }
    auto sub = gf::camera::visualFrameReady::tap_frameReady::observe(g_owner, &on_frame_ready, /*priority=*/-100,
                                                                     /*flags=*/0, "camera/VisualFrameReady");
    if (!sub) {
        logf(KILN_LOG_WARN, "camera: kiln.gate.functions refused the tap at camera/VisualFrameReady (%d)",
             static_cast<int>(sub.status()));
        why_off(bits, KILN_CAP_REASON_FAULTED, "kiln.gate.functions refused the tap at camera/VisualFrameReady");
        return false;
    }
    sub.detach();
    return true;
}

}  // namespace

void local_start(const KilnApi* api, KilnOwner owner, Core* core, bool client_side) {
    g_api = api;
    g_owner = owner;
    g_core = core;
    if (!client_side) return;
    gf::bind_from(api);

    RenderLayout layout;
    std::string why;
    const bool laid_out = RenderLayout::make([](const char* n, int64_t* out) { return g_api->constant(str(n), out) == KILN_OK; }, &layout, &why);
    if (!laid_out) {
        logf(KILN_LOG_WARN, "camera: the renderer's layout does not check out (%s): the client camera is off", why.c_str());
        why_off(kClientBits, KILN_CAP_REASON_SYMBOL_MISSING, "the renderer's camera layout on this game build: " + why);
    }
    g_frames.set_layout(laid_out ? layout : RenderLayout{});

    const bool have_gf = gf::bound() != nullptr;
    if (!have_gf) {
        logf(KILN_LOG_WARN, "camera: kiln.gate.functions is unavailable: the client camera is off");
        why_off(kClientBits, KILN_CAP_REASON_SERVICE_OLDER, "kiln.gate.functions is unavailable");
    }

    // the local player and the sampler's GetComponent (resolved via kiln.gate.functions; no hook of its own)
    // Admission for every local write resolves the local player, even for requests that never sample a target.
    const auto* client = static_cast<const KilnClientApi*>(api->service(str(KILN_CLIENT_SERVICE), KILN_CLIENT_VERSION));
    g_client = client && client->header.size >= offsetof(KilnClientApi, state) + sizeof(client->state) && client->state
                   ? client : nullptr;
    const bool has_get_component = gf::world::getComponent::is_resolved();
    std::string layout_why;
    g_sampling = g_client && has_get_component && render_transform_layout(&layout_why);
    if (g_sampling) {
        g_source.enabled = true;
    } else {
        const char* missing = !client ? "kiln.client is not here" : !g_client ? "kiln.client has no state callback" :
                              !has_get_component ? "symbol GetComponent: not resolved on this game build" : nullptr;
        logf(KILN_LOG_WARN, "camera: the client sampler is off (%s): no follow profile", missing ? missing : layout_why.c_str());
        // checked after the hooks below: a missing hook is the first reason of those rows
        layout_why = missing ? missing : "the player's position cannot be read: " + layout_why;
    }

    KilnHandle h = 0;
    const bool lifecycle = api->subscribe_world(owner, &on_world, nullptr, &h) == KILN_OK;
    if (!lifecycle) why_off(kClientBits, KILN_CAP_REASON_SERVICE_OLDER, "the client world's start and stop cannot be followed");
    const bool snapshot_row = api->feature(str("camera.rendered_snapshot"));
    const bool fov_row = api->feature(str("camera.local_fov")), pose_row = api->feature(str("camera.local_pose"));
    const bool profile_row = api->feature(str("camera.local_profile")), shake_row = api->feature(str("camera.local_shake"));
    // camera.local_aim: the pose rows' hooks and kiln.client's input path (no sigdb row of its own: kiln.client's ready()
    // checks client.input_observation, client.game_input_sites, client.local_player and render.camera)
    const auto* aim = static_cast<const KilnClientAimInternalApi*>(api->service(str(KILN_CLIENT_AIM_INTERNAL_SERVICE), KILN_CLIENT_AIM_INTERNAL_VERSION));
    g_aim_api = aim && aim->header.version == KILN_CLIENT_AIM_INTERNAL_VERSION && aim->header.size >= sizeof(KilnClientAimInternalApi) &&
                aim->ready && aim->bind && aim->publish && aim->clear && aim->stats ? aim : nullptr;
    const char* aim_why = nullptr;
    const bool aim_ready = g_aim_api && g_aim_api->ready(&aim_why);
    if (!g_aim_api)
        why_off(KILN_CAMERA_CAP_LOCAL_AIM, KILN_CAP_REASON_SERVICE_OLDER,
                "kiln.internal.client.aim is not here (kiln-core.dll of another build, or a kiln/services DLL without internal access)");
    else if (!aim_ready)
        why_off(KILN_CAMERA_CAP_LOCAL_AIM, KILN_CAP_REASON_SYMBOL_MISSING, std::string("the player's input camera: ") + (aim_why ? aim_why : "not available"));
    if (!pose_row) why_off(KILN_CAMERA_CAP_LOCAL_AIM, KILN_CAP_REASON_SYMBOL_MISSING, "the sigdb row camera.local_pose is off on this game build");
    // a sigdb row that is off: its own reason (a symbol or a constant of it did not resolve on this game build)
    const struct {
        bool on;
        uint64_t bit;
        const char* row;
    } sig[] = {{snapshot_row, KILN_CAMERA_CAP_RENDERED_SNAPSHOT, "camera.rendered_snapshot"}, {fov_row, KILN_CAMERA_CAP_LOCAL_FOV, "camera.local_fov"},
               {pose_row, KILN_CAMERA_CAP_LOCAL_POSE, "camera.local_pose"}, {profile_row, KILN_CAMERA_CAP_LOCAL_PROFILE, "camera.local_profile"},
               {shake_row, KILN_CAMERA_CAP_LOCAL_SHAKE, "camera.local_shake"}};
    for (const auto& x : sig)
        if (!x.on) why_off(x.bit, KILN_CAP_REASON_SYMBOL_MISSING, std::string("the sigdb row ") + x.row + " is off on this game build");
    // the backend exists before a hook can call it (it serves nothing until set_serving below)
    g_backend = std::make_unique<LocalBackend>(core, &g_frames, &g_board, &g_clock, &g_world);
    if (g_sampling) g_backend->set_refresh(&refresh_samples, nullptr);
    if (aim_ready) g_backend->set_aim(&g_aim);
    bool selection = false, captured = false;
    if (laid_out && have_gf && lifecycle && (snapshot_row || fov_row || pose_row || profile_row || shake_row)) {
        // the selection: a selection id per frame, and the one place a visual request is written
        selection = install_select(kWriteBits);
        g_frames.set_selection_hooked(selection);
        // the capture: the snapshot, and the frame that confirms what the selection wrote
        captured = install_capture(kClientBits);
    }
    if (!g_client) why_off(kWriteBits, client ? KILN_CAP_REASON_SERVICE_OLDER : KILN_CAP_REASON_SERVICE_MISSING, layout_why);
    else if (!g_sampling) why_off(kSampledBits, KILN_CAP_REASON_SYMBOL_MISSING, layout_why);
    // terrain and buildings round a follow camera (COLLISION_CLOSER)
    std::string voxels_why;
    VoxelSource* voxels = have_gf ? game_voxels(api, [](uint32_t epoch) { if (g_backend) g_backend->note_closer_fault(epoch); }, &voxels_why) : nullptr;
    g_backend->set_voxels(voxels);
    if (!profile_row) why_off(KILN_CAMERA_CAP_LOCAL_CLOSER | KILN_CAMERA_CAP_LOCAL_MOTION | KILN_CAMERA_CAP_LOCAL_TILT, KILN_CAP_REASON_SYMBOL_MISSING, "the sigdb row camera.local_profile is off on this game build");
    if (!pose_row) why_off(KILN_CAMERA_CAP_LOCAL_KICK, KILN_CAP_REASON_SYMBOL_MISSING, "the sigdb row camera.local_pose is off on this game build");
    if (!voxels) why_off(KILN_CAMERA_CAP_LOCAL_CLOSER, KILN_CAP_REASON_SYMBOL_MISSING, "terrain cannot be read: " + voxels_why);
    g_snapshot = captured && snapshot_row;
    if (g_snapshot) core->set_local_read_caps(KILN_CAMERA_CAP_RENDERED_SNAPSHOT);
    // a write needs both hooks (Applied only after the capture saw it); a follow profile also the sampler (its target)
    if (selection && captured && g_client) {
        const uint64_t levels_available = levels::available();
        g_serving |= levels_available;
        g_backend->set_level_binder(&levels::bind);
        if (!(levels_available & KILN_CAMERA_CAP_LOCAL_CUT))
            why_off(KILN_CAMERA_CAP_LOCAL_CUT, KILN_CAP_REASON_SYMBOL_MISSING, "the primary view or its scene projection is unavailable");
        if (!(levels_available & KILN_CAMERA_CAP_LOCAL_DETAIL))
            why_off(KILN_CAMERA_CAP_LOCAL_DETAIL, KILN_CAP_REASON_SYMBOL_MISSING, "terrain detail needs the primary view, render.brickFocus and render.sceneMesher");
        if (fov_row) g_serving |= KILN_CAMERA_CAP_LOCAL_FOV;
        if (pose_row) g_serving |= KILN_CAMERA_CAP_LOCAL_POSE | KILN_CAMERA_CAP_LOCAL_KICK;
        if (profile_row && g_sampling) g_serving |= KILN_CAMERA_CAP_LOCAL_PROFILE | KILN_CAMERA_CAP_LOCAL_MOTION | KILN_CAMERA_CAP_LOCAL_TILT | (voxels ? KILN_CAMERA_CAP_LOCAL_CLOSER : 0);
        if (shake_row) g_serving |= KILN_CAMERA_CAP_LOCAL_SHAKE;
        if (pose_row && aim_ready) g_serving |= KILN_CAMERA_CAP_LOCAL_AIM;  // the input path itself goes in at the first AimToo
    }
    g_backend->set_serving(g_serving);
    core->set_backend(KILN_CAMERA_LOCAL_VISUAL, g_backend.get());
    if (selection && captured && g_serving) {
        static const kphoto::Api photo{
            {sizeof(kphoto::Api), 1},
            [](kphoto::Pin& p, kphoto::Withdraw fn) { return g_backend->pin_photo(p, fn); },
            [](const kphoto::Pin& p, bool publish) { return g_backend->valid_photo(p, publish); },
            [](uint64_t id) { g_backend->release_photo(id); },
            [](const kphoto::Pin& p, uintptr_t renderer, kphoto::Draw& d) {
                return g_frames.selected_photo(Renderer(g_mem, g_frames.layout(), renderer), p, d);
            },
            [](const kphoto::Pin& p, uintptr_t renderer, const kphoto::Draw& d) {
                return g_frames.captured_photo(Renderer(g_mem, g_frames.layout(), renderer), p, d);
            },
            &local_brick_status};
        if (api->register_service(owner, {kphoto::service, sizeof kphoto::service - 1}, &photo) != KILN_OK)
            logf(KILN_LOG_WARN, "camera: the render service cannot check the camera of a photo");
    }
    logf(KILN_LOG_INFO, "camera: client side %s (rendered snapshot %s, local bits 0x%llx, sampler %s)", selection && captured ? "hooked" : "not hooked",
         g_snapshot ? "on" : "off", static_cast<unsigned long long>(g_serving), g_sampling ? "on" : "off");
}

bool local_pre(const KilnTickInfo* tick) {
    if (!g_backend) return false;
    if (g_serving & KILN_CAMERA_CAP_LOCAL_AIM) g_aim.refresh();
    if (g_frames.level_gen()) levels::warnings();
    const uint64_t step = tick ? tick->step : 0;
    g_last_step.store(step, std::memory_order_release);
    if (g_sampling) {
        const uint32_t epoch = g_frames.epoch();
        uint32_t targets[kSampleSlots];
        const uint32_t n = g_backend->targets(targets, kSampleSlots - 1);
        g_sampler.sample(epoch, step, g_world.local_player(), targets, n);
        if (epoch && g_sampler.faulted(epoch)) g_backend->note_sample_fault(epoch);  // until the next world
    }
    g_frames.set_sample_step(step);
    return g_backend->step();
}

const char* local_why(uint64_t bit, uint32_t* reason) {
    const int i = bit_index(bit);
    if (!i || !g_backend) return nullptr;
    if (bit == KILN_CAMERA_CAP_LOCAL_AIM && (g_serving & bit) && !g_aim.available()) {
        *reason = KILN_CAP_REASON_FAULTED;
        return "the input observation or message guard is unavailable";
    }
    // a fault of this world first: it says when the row comes back
    if ((bit & kWriteBits) && (g_serving & bit) && g_backend->faulted()) {
        *reason = KILN_CAP_REASON_FAULTED;
        return "a camera write or the frame capture faulted in this client world: off until the next world";
    }
    const uint32_t ep = g_frames.epoch();
    if ((bit & kSampledBits) && (g_serving & bit) && ep && g_sampler.faulted(ep)) {
        *reason = KILN_CAP_REASON_FAULTED;
        return "reading the followed target's position faulted in this client world: off until the next world";
    }
    if (bit == KILN_CAMERA_CAP_LOCAL_CLOSER && (g_serving & bit) && g_backend->closer_faulted()) {
        *reason = KILN_CAP_REASON_FAULTED;
        return "reading the terrain round the camera faulted in this client world: off until the next world";
    }
    if (!g_why[i].reason) return nullptr;
    *reason = g_why[i].reason;
    return g_why[i].text.c_str();
}

KilnResult local_get_visual(KilnCameraVisual* out, uint32_t* out_reason) {
    if (!out || !out_reason || out->size < KILN_CAMERA_VISUAL_V1_BYTES) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_snapshot) return KILN_ERR_UNAVAILABLE;
    *out_reason = g_frames.get_visual(out);
    return KILN_OK;
}

}  // namespace kcam
