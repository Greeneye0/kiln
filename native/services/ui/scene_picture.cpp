// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14: a game-owned picture of the scene kept between frames)
// gate: binder localRender (Kiln-owned images of the game's own graph, made only while something of a frame shows one)
// The game side of scene_picture_core.h and view_target_core.h. The images are the game's: preview/ImageAllocate makes them in the graph the
// frame is recorded in, preview/ImageRelease gives them back once the GPU is past the last frame that named them. The
// pump runs on the game's render thread from the character preview's RecordHook link, before that frame's passes.
//
// Demand: nothing is hooked, allocated or read before the first lease. While one lives, the link before the game's
// graph destructor is in: it is the last moment to give the images back. It goes again after the last image did.
// A fault in a game call turns the pictures off for the session, with one line in the log.
#include <windows.h>

#include <atomic>
#include <mutex>

#include "faces.h"
#include "game_functions/render.g.h"
#include "gpu_frames.h"
#include "native_images.h"
#include "scene_picture.h"
#include "ui.h"
#include "work_time.h"

namespace kui::scene_pictures {
namespace {
namespace gf = kiln::gate::functions;

struct GameEngine final : kpicture::Engine {
    kpicture::Call allocate(uint64_t graph, uint32_t width, uint32_t height, bool depth, kpicture::Ref* out) override {
        return native_images::scene_image(graph, width, height, depth, &out->graph, &out->id);
    }
    kpicture::Call release(uint64_t graph, kpicture::Ref* ref) override {
        return native_images::scene_image_release(graph, ref->graph, ref->id);
    }
};
struct TargetEngine final : ktarget::Engine {
    kpicture::Call allocate(uint64_t graph, uint32_t width, uint32_t height, bool depth, kpicture::Ref* out) override {
        return native_images::view_target_image(graph, width, height, depth, &out->graph, &out->id);
    }
    kpicture::Call release(uint64_t graph, kpicture::Ref* ref) override {
        return native_images::scene_image_release(graph, ref->graph, ref->id);
    }
};
GameEngine engine;
TargetEngine target_engine;
kpicture::Core core(engine);
ktarget::Core targets(target_engine);
std::atomic<bool> stopped{}, said{};
std::atomic<bool> linked{};  // the link is in: a lease or an image may be left. Written under its lock
bool needed() { return core.busy() || targets.busy(); }

// The link before the graph's destructor. Never destroyed: static destructors must not call into kiln-core at exit.
struct Link {
    std::mutex mu;
    gf::Subscription closing;
};
Link& link() {
    static auto* l = new Link;
    return *l;
}
void say_fault() {
    if ((core.off() || targets.off()) && !said.exchange(true))
        logf(KILN_LOG_WARN, "render: %s are off: a call for a game image failed",
             core.off() ? "pictures of the world on meshes" : "second views");
}
void close_graph(gf::render::graphClose::BeforeEvent& ev) {
    uintptr_t graph = 0;
    if (!native_images::read_word(reinterpret_cast<uintptr_t>(ev.ownerSlot), &graph) || !graph) return;
    core.close(graph);
    targets.close(graph);
    say_fault();
}
// One lock around the link and the lease: the pump drops the link only while no lease and no image is left, so a lease
// that ends before its image was made, or was refused, leaves nothing behind either. `take`: the new lease's number,
// 0: refused; `give` ends it.
template <class Take, class Give> Lease lease(const char** why, const char* refused, Take&& take, Give give) {
    const auto no = [&](const char* text) -> Lease { if (why) *why = text; return {}; };
    auto& l = link();
    std::lock_guard lock(l.mu);
    if (stopped.load(std::memory_order_acquire)) return no("The game is closing.");
    if (!l.closing) l.closing = gf::render::graphClose::before<&close_graph>(g_owner);
    if (!l.closing) return no("The link to the game's graphics could not be installed.");
    linked.store(true, std::memory_order_release);
    auto id = std::make_unique<uint64_t>(take());
    if (!*id) return no(refused);
    return Lease(id.release(), [give](const uint64_t* p) {
        give(*p);
        delete p;
    });
}
}  // namespace

Lease keep(KilnOwner owner, KilnHandle texture, uint32_t width, uint32_t height, bool depth, const char** why) {
    const auto no = [&](const char* text) -> Lease { if (why) *why = text; return {}; };
    if (!faces_depth::pictures_ok()) return no("This game build has no picture of the world for the game's own passes.");
    if (!native_images::scene_images_ok()) return no("This game build cannot make images for the game's own passes.");
    return lease(why, core.off() ? "The game's images are off after a failed call." : "The mod has gone.",
                 [&] { return core.bind(owner, texture, width, height, depth); }, [](uint64_t id) { core.unbind(id); });
}
Lease keep_target(KilnOwner owner, uint32_t width, uint32_t height, const char** why) {
    if (!native_images::view_targets_ok()) {
        if (why) *why = "This game build cannot make the images a second view is drawn into.";
        return {};
    }
    return lease(why, targets.off() ? "The game's images are off after a failed call." : "The mod has gone, or the view has no size.",
                 [&] { return targets.keep(owner, width, height); }, [](uint64_t id) { targets.drop(id); });
}
bool target(const Lease& lease, uintptr_t graph, uint64_t frame, ktarget::Target* out, const char** why) {
    if (lease) return targets.use(*lease, graph, frame, out, why);
    if (why) *why = "The view has ended.";
    return false;
}
bool leased() { return core.leased(); }
bool expects(KilnHandle texture) { return core.expects(texture); }
void drop(KilnHandle texture) { core.drop(texture); }
void retire(KilnOwner owner) {
    core.retire(owner);
    targets.retire(owner);
}
void invalidate() {
    core.invalidate();
    targets.invalidate();
}

bool begin(KilnHandle texture, uint64_t graph, const kpicture::Description& what, kpicture::Write* out) {
    return core.begin(texture, graph, what, out);
}
void abandon(uint64_t serial) { core.abandon(serial); }
bool unposed() { return core.unposed(); }
void pose(uint64_t view, uint64_t frame, const kpicture::Camera& camera) { core.pose(view, frame, camera); }
bool sample(uint64_t lease, uintptr_t graph, uint64_t frame, kpicture::Shown* out, const char** why) {
    return core.sample(lease, graph, frame, out, why);
}
bool pending(KilnHandle texture, uint64_t serial) { return core.pending(texture, serial); }
void executed(uint64_t serial) { core.executed(serial); }
bool latest(uint64_t lease, kpicture::Description* out, const char** why) { return core.latest(lease, out, why); }

bool busy() { return linked.load(std::memory_order_relaxed); }
void frame(uintptr_t app) {
    if (!busy() || stopped.load(std::memory_order_acquire)) return;
    const work_time::Own time(work_time::Part::pictures);
    KilnRenderGpuFrames clock{};
    clock.size = sizeof clock;
    const uintptr_t graph = needed() ? native_images::graph_of(app) : 0;
    if (graph && gpu_frames::query(&clock) == KILN_OK && clock.available) {
        core.pump(graph, clock.next, clock.completed, clock.frames_in_flight);
        targets.pump(graph, clock.next, clock.completed);
        say_fault();
    }
    if (needed()) return;
    auto& l = link();
    std::lock_guard lock(l.mu);
    if (needed()) return;
    l.closing.reset();
    linked.store(false, std::memory_order_release);
}
void shutdown() {
    stopped.store(true, std::memory_order_release);
    invalidate();
    auto& l = link();
    std::lock_guard lock(l.mu);
    l.closing.reset();
    linked.store(false, std::memory_order_release);
}
}  // namespace kui::scene_pictures
