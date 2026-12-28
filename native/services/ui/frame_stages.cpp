// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14, stage order)
// Copyright (c) 2026 Greeneye0 (The Worst Map Mod 1.4.7, finished colour selection)
// gate: binder localRender (client-only render links, borrowed scene, graph and input records)
// gate: raw-function next<Fn> calls only the continuation supplied by kiln.gate.functions wrap or wrap_call.
#include <windows.h>
#include <cstring>
#include <utility>
#include "frame_stages.h"
#include "mesh_draw.h"
#include "scene_picture.h"
#include "render_texture.h"
#include "gpu_frames.h"
#include "vk_work_gate.h"
#include "work_time.h"
#include "game_functions/render.g.h"
#include "ui.h"

namespace kui::stages {
namespace {
namespace gf = kiln::gate::functions;
namespace render = gf::render;
struct Layout {
    int64_t host{}, client{}, world{}, scene{}, state{}, post{}, aa{}, colour{}, output{}, input_colour{};
    int64_t preview{}, preview_scene{};
    int64_t camera{}, projection{}; // of the call that returned (0: not on this build)
    bool glow{}, final{}, can_preview{};
};
bool load_layout(Layout& l) {
    auto field = [](const char* key, int64_t& v) {
        return g_api->constant({key, std::strlen(key)}, &v) == KILN_OK && v > 0 && v < (1 << 24) && !(v % 8);
    };
    auto feature = [](const char* key) { return g_api->feature({key, std::strlen(key)}); };
    int64_t ready{}, state{};
    if (!g_api->feature || !g_api->constant || !g_api->session || !feature("render.frame_stages") ||
        !field("preview/app.client_host", l.host) || !field("preview/client_host.client", l.client) ||
        !field("camera/render.client_world", l.world) || !field("preview/client.ready", ready) ||
        !field("stages/client.scene", l.scene) || l.scene != ready ||
        !field("preview/scene.view", state) || !field("stages/scene.view", l.state) || state != l.state ||
        !field("stages/view.colour", l.colour)) return false;
    l.glow = feature("render.frame_glow") && field("stages/view.post", l.post);
    l.can_preview = field("preview/client.preview", l.preview) && field("preview/instance.scene", l.preview_scene);
    l.final = feature("render.frame_output") && field("stages/view.output", l.output) && l.output != l.colour;
    if (!field("stages/view.aa", l.aa) || !field("upscale/client.in.color", l.input_colour)) l.aa = 0;
    if (!feature("render.mesh_space") || !field("mesh/state.view", l.camera) || !field("mesh/state.projection", l.projection))
        l.camera = l.projection = 0;
    return true;
}

template<class T> bool get(uintptr_t p, int64_t offset, T& value) {
    if (!p || offset < 0 || p > UINTPTR_MAX - uintptr_t(offset) - sizeof(T)) return false;
    __try { std::memcpy(&value, reinterpret_cast<const void*>(p + offset), sizeof value); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

// Exactly the leaf checked by @stages/Predicate. A nonzero mode alone does not mean an
// output was written. The four pointers are compared only, never followed.
struct Predicate {
    uint8_t mode, reserved[7];
    uintptr_t backend[4];
    uint8_t enabled[4];
    bool output() const {
        if (mode) for (unsigned i = 0; i != 4; ++i) if (backend[i] && enabled[i]) return true;
        return false;
    }
};
// kiln-game-value: sigdb @stages/Predicate checks the exact four enable bytes against the final-colour caller.
static_assert(offsetof(Predicate, enabled) == 40);
using View = void* (*)(void*, void*, void*, void*, void*);
using Pass = void* (*)(void*, void*, void*);
using Record = void (*)(void*, void*, void*);
struct Link {
    KilnHandle handle{};
    void* next{}; // GF publishes this before entry and keeps the continuation resident after removal
};
Link links[unsigned(Place::count)];
template<class Fn> Fn next(Place p) { return reinterpret_cast<Fn>(links[unsigned(p)].next); }
std::atomic<bool> accepting{};
struct Game final : Backend {
    Layout layout{};
    std::once_flag init;
    bool checked{};
    bool attach(Place) override;
    void detach(Place p) override {
        auto& link = links[unsigned(p)];
        gf::bound()->unsubscribe(link.handle);
        link.handle = 0;
    }
    bool gone(KilnOwner owner) override { return owner_gone(owner); }
    void warn(uint32_t bits, const char* why) override {
        logf(KILN_LOG_WARN, "render: world stages 0x%x unavailable (%s)", bits, why);
    }
    bool identify(Frame& f) override {
        KilnSessionInfo s{};
        s.size = sizeof s;
        if (g_api->session(&s) != KILN_OK || !s.worlds[KILN_WORLD_CLIENT] || !s.sessions[KILN_WORLD_CLIENT]) {
            f.reason = KILN_RENDER_STAGES_NO_FRAME;
            return false;
        }
        uintptr_t app{}, host{}, client{}, scene{}, world{};
        KilnRenderGpuFrames clock{};
        if (vkwork::gate.stopped() || !gpu_frames::recording(app, f.graph, f.device, clock)) {
            f.reason = KILN_RENDER_STAGES_DEVICE;
            return false;
        }
        if (!get(app, layout.host, host) || !get(host, layout.client, client) ||
            !get(client, layout.scene, scene) || !scene || !get(client, layout.world, world) ||
            world != s.worlds[KILN_WORLD_CLIENT]) {
            f.reason = KILN_RENDER_STAGES_NO_FRAME;
            return false;
        }
        if (scene != uintptr_t(f.scene)) {
            uintptr_t preview{}, stock{};
            if (layout.can_preview && f.scene && get(client, layout.preview, preview) &&
                get(preview, layout.preview_scene, stock) && stock == uintptr_t(f.scene)) f.kind = Kind::preview;
            return false;
        }
        if (!f.context || !f.input || !f.target || !get(scene, layout.state, f.state) || !f.state) {
            f.reason = KILN_RENDER_STAGES_LAYOUT;
            return false;
        }
        f.client = client;
        f.number = clock.next;
        f.completed = clock.completed;
        f.session = s.sessions[KILN_WORLD_CLIENT];
        f.kind = Kind::primary;
        return true;
    }
    bool matches(Frame& f) {
        Frame now{};
        now.scene = f.scene;
        now.context = f.context;
        now.input = f.input;
        now.target = f.target;
        return identify(now) && now.number == f.number && now.session == f.session &&
               now.state == f.state && now.device == f.device && now.graph == f.graph && now.client == f.client;
    }
    bool complete(Frame& f, void* result) override {
        uint32_t flags{};
        return matches(f) && get(uintptr_t(result), 0, flags) && (flags & 1u);
    }
    bool image(Frame& f, Stage& s) override {
        if (!s.scope || !s.object || !s.description || !matches(f) ||
            !get(f.state, layout.colour, s.colour) || s.colour.graph != f.graph || !s.colour.id) return false;
        Image input{};
        switch (s.bit) {
        case KILN_RENDER_BEFORE_WATER: return true; // only caller, no state argument
        case KILN_RENDER_BEFORE_EFFECTS: return uintptr_t(s.object) == f.state;
        case KILN_RENDER_BEFORE_GLOW: {
            uintptr_t post{};
            return get(f.state, layout.post, post) && post == uintptr_t(s.object) &&
                   get(uintptr_t(s.description), 0, input) && input == s.colour;
        }
        case KILN_RENDER_BEFORE_AA:
        case KILN_RENDER_AFTER_SCENE:
            if (uintptr_t(s.object) != f.state + layout.aa ||
                !get(uintptr_t(s.description), layout.input_colour, input) || input != s.colour) return false;
            if (s.bit == KILN_RENDER_BEFORE_AA) return true;
            Predicate p{};
            if (!layout.final || !get(f.state, layout.aa, p)) return false;
            if (!p.output()) return true;
            return get(f.state, layout.output, s.colour) && s.colour.graph == f.graph &&
                   s.colour.id && s.colour != input;
        }
        return false;
    }
    void visit(Frame& f, const Stage& s) override { mesh::visit(f,s); }
};
Game game;
Router router(game);

// The scene draw writes its matrices only when it is done: before that they are the frame before's.
void pose_pictures(uint64_t view, const Frame& f) {
    kpicture::Camera c;
    if (game.layout.camera && get(f.state, game.layout.camera, c.view) && get(f.state, game.layout.projection, c.projection))
        scene_pictures::pose(view, f.number, c);
}
void* view(void* result, void* scene, void* context, void* input, void* target) {
    auto original = next<View>(Place::view);
    Frame f{};
    f.scene = scene;
    f.context = context;
    f.input = input;
    f.target = target;
    Scope scope(&f);
    if (!scope.saved) router.begin(f);
    else if (scope.saved->kind != Kind::primary) f.kind = scope.saved->kind;
    void* answer = original(result, scene, context, input, target);
    if (scene_pictures::unposed() && f.kind == Kind::primary) pose_pictures(0, f);
    if (f.epoch) router.finish(f, answer == result ? answer : nullptr);
    return answer;
}
template<Place place> void* before(void* scope, void* object, void* desc) {
    auto original = next<Pass>(place);
    router.stage({masks[unsigned(place)], place, scope, object, desc});
    void* result = original(scope, object, desc);
    if constexpr (place == Place::water) {
        if (current && current->kind == Kind::primary && !current->visiting &&
            (current->seen & KILN_RENDER_BEFORE_WATER)) current->water_returned = true;
    }
    return result;
}

// The outside link brackets the upscaler and the depth consumer regardless of registration
// order. Only a completed invocation through the inner link can supply AfterScene.
struct Recording {
    void *scope, *state, *input;
    bool complete{};
    Recording* parent;
    static thread_local Recording* active;
    Recording(void* s, void* st, void* i) : scope(s), state(st), input(i), parent(active) { active = this; }
    PhotoPass saved = std::exchange(photo_pass, {});
    ~Recording() { active = parent; photo_pass = saved; }
};
thread_local Recording* Recording::active{};
void witness(void* scope, void* state, void* input) {
    auto* r = Recording::active;
    next<Record>(Place::witness)(scope, state, input);
    if (r && r->scope == scope && r->state == state && r->input == input) {
        r->complete = true;
        if (!r->parent && current && current->photo && router.live(*current)) {
            Stage s{KILN_RENDER_BEFORE_AA, Place::record, scope, state, input};
            if (game.image(*current, s)) {
                ++current->photo_passes;
                photo_pass = {current, scope, state, input, s.colour};
            }
        }
    }
}
void record(void* scope, void* state, void* input) {
    auto original = next<Record>(Place::record);
    Recording r(scope, state, input);
    if (!r.parent) router.stage({KILN_RENDER_BEFORE_AA, Place::record, scope, state, input});
    original(scope, state, input);
    if (!r.parent && r.complete) router.stage({KILN_RENDER_AFTER_SCENE, Place::record, scope, state, input});
}
bool Game::attach(Place p) {
    const auto* api = gf::bound();
    if (!api || api->header.size < offsetof(KilnGateFunctionsApi, wrap) + sizeof api->wrap ||
        !api->wrap || !api->unsubscribe) return false;
    std::call_once(init, [&] { checked = load_layout(layout); });
    if (!checked) return false;
    auto& link = links[unsigned(p)];
    KilnHookOrder order{};
    order.size = sizeof order;
    order.priority = p == Place::witness ? INT32_MIN : 100;
    auto wrap = [&](uint32_t id, auto fn) {
        return api->wrap(g_owner, id, &order, reinterpret_cast<void*>(fn), &link.next, &link.handle) == KILN_OK;
    };
    switch (p) {
    case Place::view: return wrap(render::view::kStableId, &view);
    case Place::water: return wrap(render::preWater::kStableId, &before<Place::water>);
    case Place::glow: return layout.glow && wrap(render::glowPre::kStableId, &before<Place::glow>);
    case Place::record: return layout.aa && wrap(render::passRecord::kStableId, &record);
    case Place::witness: return layout.final && wrap(render::passRecord::kStableId, &witness);
    case Place::effects1: return render::sceneDraw::call_firstEffectPass::wrap(g_owner, &order,
        reinterpret_cast<void*>(&before<Place::effects1>), &link.next, &link.handle, api) == KILN_OK;
    case Place::effects2: return render::sceneDraw::call_secondEffectPass::wrap(g_owner, &order,
        reinterpret_cast<void*>(&before<Place::effects2>), &link.next, &link.handle, api) == KILN_OK;
    case Place::effects3: return render::sceneDraw::call_thirdEffectPass::wrap(g_owner, &order,
        reinterpret_cast<void*>(&before<Place::effects3>), &link.next, &link.handle, api) == KILN_OK;
    default: return false;
    }
}
} // namespace

bool photo_complete(Frame& f, void* result) {
    return result && router.live(f, KILN_RENDER_AFTER_SCENE) && game.complete(f, result);
}

bool secondary_colour(const Frame& f, const void* state, const void* input, Image& colour) {
    if (f.kind != Kind::secondary || !f.view || !f.state || !f.graph || !g_api) return false;
    std::call_once(game.init, [&] { game.checked = load_layout(game.layout); });
    const auto& l = game.layout;
    Image own{}, read{};
    if (!game.checked || !l.aa || uintptr_t(state) != f.state + l.aa || !get(f.state, l.colour, own) ||
        !get(uintptr_t(input), l.input_colour, read) || own != read || own.graph != f.graph || !own.id) return false;
    colour = own;
    Predicate p{};
    if (!l.final || !get(f.state, l.aa, p) || !p.output()) return true;
    return get(f.state, l.output, colour) && colour.graph == f.graph && colour.id && colour != own;
}

bool identify(Frame& f) {
    if (!g_api) return false;
    std::call_once(game.init, [&] { game.checked = load_layout(game.layout); });
    return game.checked && game.identify(f) && f.kind == Kind::primary;
}
void pose(const Frame& f) {
    if (f.kind == Kind::secondary && f.view && scene_pictures::unposed()) pose_pictures(f.view, f);
}

void ready(bool cleanup) { accepting.store(cleanup, std::memory_order_release); }
KilnResult KILN_CALL watch(KilnOwner owner, uint32_t mask, KilnHandle* out) {
    if (out) *out = 0;
    if (!accepting.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    return router.watch(owner, mask, out);
}
KilnResult KILN_CALL read(KilnOwner owner, KilnHandle handle, KilnRenderStages* out) { return router.read(owner, handle, out); }
void retire(KilnOwner owner) {
    if (owner) {
        mesh::retire(owner);
        scene_pictures::retire(owner);
        router.retire(owner);
    }
}
void invalidate(uint32_t reason) {
    rtex::stop_photo();
    router.invalidate(reason);
    mesh::invalidate(reason);
    scene_pictures::invalidate();
    work_time::invalidate();
}
void shutdown() {
    accepting.store(false, std::memory_order_release);
    rtex::stop_photo();
    mesh::shutdown();
    scene_pictures::shutdown();
    work_time::shutdown();
    router.retire(0);
}
} // namespace kui::stages
