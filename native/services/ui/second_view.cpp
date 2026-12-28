// SPDX-License-Identifier: MIT
// How the game's renderer is asked for a second view (made, joined, stepped, drawn before the player's own, taken down), its
// surrounding light, the coarse start of its terrain and the mesher held back meanwhile after Town Portals 2.0.14,
// Copyright (c) 2026 GreeneyeDS.
//
// kiln.ui: a second view of the world, the game's side (since 1.0). second_view_core.h decides what is done when; this file does
// it. Seven links, all put in with the first view a mod asks for and taken out after the last:
//   render.sceneTick     after the player's scene was stepped: the views' lives, and the step of the one drawn in this frame
//   render.view          before the player's view is drawn: that one drawing
//   render.viewDestroy   the player's view goes, or
//   render.sceneBind     its scene is joined to another world: every second view goes first
//   render.renderScale   the size a second view is drawn at (the game would steer it by the whole frame's time)
//   render.projectionMatrix at its two places in a drawing: the lens of an opening
// Nothing of the player's view is written. Its own input record is, for the length of the second view's call, and put back
// before the player's is drawn (InputPatch).
// gate: binder localRender (the renderer's own records of one view; client only)
// gate: raw-function each wrapper calls only the continuation supplied by kiln.gate.functions wrap or wrap_call
#include <windows.h>

#include <cstring>
#include <mutex>
#include <optional>

#include "frame_stages.h"
#include "game_functions/render.g.h"
#include "gpu_frames.h"
#include "render_texture_vk.h"
#include "scene_picture.h"
#include "second_view.h"
#include "second_view_core.h"
#include "second_view_scene.h"
#include "second_view_sync.h"
#include "ui.h"
#include "view_room.h"
#include "vk_work_gate.h"
#include "work_time.h"

namespace kui::wview {
namespace {
namespace gf = kiln::gate::functions;
namespace render = gf::render;

struct GameMem final : Mem {
    bool read(void* out, uintptr_t at, size_t bytes) override { return at > 0xffff && copy(out, reinterpret_cast<const void*>(at), bytes); }
    bool write(uintptr_t at, const void* from, size_t bytes) override { return at > 0xffff && copy(reinterpret_cast<void*>(at), from, bytes); }
};
GameMem g_mem;

enum class Way : unsigned { tick, view, destroy, bind, scale, scene_lens, setup_lens, count };
struct Wrapped {
    KilnHandle handle = 0;
    void* first = nullptr;  // written once, before the first entry
    std::atomic<void*> renewed{nullptr};
    template <class Install> bool put(Install install) {
        // Removal never waits. Earlier continuations stay callable while a mod reinstalls the link.
        void* fresh = nullptr;
        if (install(first ? &fresh : &first, &handle) != KILN_OK) return false;
        if (fresh) renewed.store(fresh, std::memory_order_release);
        return true;
    }
};
Wrapped g_ways[unsigned(Way::count)];
template <class Fn> Fn next(Way w) {
    auto& link = g_ways[unsigned(w)];
    void* current = link.renewed.load(std::memory_order_acquire);
    return reinterpret_cast<Fn>(current ? current : link.first);
}

// The call for the player's own view that is under way: a second view is drawn with the same context and input.
struct Call {
    void* result;
    void* view;
    void* context;
    void* input;
    void* target;
};
// The second view's drawing on this thread, for the calls the game makes inside it.
struct Active {
    uintptr_t state = 0;
    const Shot* shot = nullptr;
    kphoto::View used{};
    float scale = 1;
    uint32_t size[2]{};
    uint32_t lenses = 0;  // matrices that got the opening's lens
};
thread_local Active* t_active = nullptr;

int64_t ticks() {
    LARGE_INTEGER t;
    return QueryPerformanceCounter(&t), t.QuadPart;
}
double milliseconds(int64_t ticks_) {
    static const double each = [] {
        LARGE_INTEGER f;
        return QueryPerformanceFrequency(&f), 1000.0 / double(f.QuadPart);
    }();
    return double(ticks_) * each;
}

struct Game final : Machine {
    struct Slot {
        Ledger::Ticket ticket = 0;
        SceneMemory::Hold memory;
        scene_pictures::Lease target;
        World world;             // what it was made from
        content::Sync content;
        KilnRenderView made{};
        uintptr_t view = 0;      // the game's
        uint64_t drawn = 0;      // the frame of its last drawing, by the graphics device's own count
        uint64_t timed = 0;      // the drawing whose time was taken last
        uintptr_t tree = 0;      // the tree that was told where to start
        bool committed = false, lens_said = false;
    };

    Places at{};
    std::array<Slot, kSlots> slots;
    World world_;                       // the player's, as this frame's step found it
    const void* description = nullptr;  // of the step under way
    const Call* call = nullptr;
    int64_t stepped = 0;                // the last frame's step, and the time from one to the next
    float frame_ms = 0;
    uint64_t waits_since = 0;           // the player's mesher is not ready since
    KilnRenderWork work{};
    std::atomic<bool> warned{false};

    // ---- the links ----
    bool places(const char** why) {
        static const bool good = [this] {
            if (!g_api->feature || !g_api->constant) return false;
            for (const char* f : {"render.second_view", "render.terrain_region", "render.scene_views", "render.frame_stages"})
                if (!g_api->feature({f, std::strlen(f)})) return false;
            bool all = true;
            const auto get = [&](const char* key, int64_t most, int64_t align = 4) {
                int64_t v = -1;
                const bool ok = g_api->constant({key, std::strlen(key)}, &v) == KILN_OK && v >= 0 && v < most && !(v % align);
                all &= ok;
                return ok ? uint32_t(v) : 0u;
            };
            constexpr int64_t kRecord = 1024, kObject = 1 << 20;  // kiln-game-value: not a game value: the most Kiln takes for a place
            at.asked_parts = get("views/view_asked.parts", kRecord);
            at.asked_quality = get("second/asked.quality", kRecord);
            at.view_quality = get("second/view.quality", kRecord);
            at.view_scene = get("views/view.scene", kObject, 8);
            at.view_state = get("stages/scene.view", kObject, 8);
            at.state_full = get("second/state.full", kObject);
            at.state_sizes = get("second/state.sizes", kObject, 8);
            at.state_parity = get("second/state.parity", kObject);
            at.state_scale = get("second/state.scale", kObject);
            at.state_scale_step = get("second/state.scale_step", kObject);
            at.state_mesher = get("second/state.mesher", kObject, 8);
            at.scene_root = get("views/scene.root", kObject, 8);
            at.scene_state = get("second/scene.state", kObject, 8);
            at.scene_tree = get("views/scene.tree", kObject, 8);
            at.scene_light = get("second/scene.light", kObject);
            at.mesher_ready = get("second/mesher.ready", kObject, 1);
            at.mesher_source = get("region/source", kObject, 8);
            at.mesher_other = get("region/other", kObject, 8);
            at.tree_total = get("second/tree.total", kObject);
            at.tree_free = get("second/tree.free", kObject);
            at.tree_factor = get("second/tree.factor", kObject);
            at.input_camera = get("second/input.camera", kRecord, 8);
            at.input_focus = get("second/input.focus", kRecord, 8);
            at.focus_own = get("second/focus.own", kRecord, 1);
            at.input_weather = get("second/input.weather", kRecord, 1);
            at.input_glass = get("second/input.glass", kRecord, 1);
            at.source_ready = get("second/source.ready", kRecord);
            at.source_origin = get("region/origin", kRecord);
            at.source_grid = get("second/source.grid", kRecord);
            return all;
        }();
        if (!good) *why = "a part of the game's renderer this needs was not found on this build of the game";
        return good;
    }
    uint32_t links(bool in, const char** why) override;
    template <class T> bool finished(const gf::CallResult<T>& result, const char* name) {
        if (result.status == KILN_GF_ERR_FAULTED) faulted_call = name;
        return result.ok();
    }

    // ---- the world ----
    uint64_t world() override { return wview::reserve().world(&world_) ? world_.epoch : 0; }
    bool lost() override { return vkwork::gate.stopped(); }

    // ---- made and joined ----
    static ViewBlock block(const KilnRenderView& v, uint32_t w, uint32_t h) {
        const ViewQuality q = game_quality(v, w, h, {});
        return {w, h, v.shadow_maps, v.shadow_size, (v.features & KILN_RENDER_VIEW_FOG) ? q.fog_tile : 0u, q.fog_slices};
    }
    uint32_t reserve_slot(Slot& s, const KilnRenderView& v, uint32_t w, uint32_t h) {
        const Claim c = wview::reserve().open();
        if (c.reason != KILN_RENDER_VIEWS_OK) return c.reason;
        auto hold = memory().hold(world_.root, bytes_of(block(v, w, h)).total());
        if (!hold) return scenes().give(c.ticket), hold.reason();
        s = {};
        s.ticket = c.ticket;
        s.memory = std::move(hold);
        s.world = world_;
        return KILN_RENDER_VIEWS_OK;
    }
    uint32_t reserve(uint32_t slot, KilnOwner owner, const KilnRenderView& v, uint32_t w, uint32_t h, const char** why) override {
        if (uint32_t tw = 0, th = 0; !rtex::texture_size(owner, v.texture, &tw, &th))
            return *why = "its render texture ended", uint32_t(KILN_RENDER_VIEWS_TEXTURE);
        return reserve_slot(slots[slot], v, w, h);
    }
    uint32_t pictures(uint32_t slot, KilnOwner owner, uint32_t w, uint32_t h, const char** why) override {
        slots[slot].target = scene_pictures::keep_target(owner, w, h, why);
        return slots[slot].target ? KILN_RENDER_VIEWS_OK : KILN_RENDER_VIEWS_FAILED;
    }
    uint32_t create(uint32_t slot, const KilnRenderView& v, uint32_t w, uint32_t h, const char** why, bool& discard) override {
        Slot& s = slots[slot];
        alignas(16) auto asked = s.world.create;
        if (s.world.epoch != world_.epoch || !describe(asked, at, v, w, h)) return KILN_RENDER_VIEWS_LAYOUT;
        const SceneMemory::OwnTree own(memory());
        if (!own) return KILN_RENDER_VIEWS_FAILED;
        // kiln-game-value: kept: render/ViewCreate's answer: a code, 0 when it worked, and the view 8 bytes in
        alignas(16) uint8_t answer[32];
        std::memset(answer, 0xff, sizeof answer);
        const auto made = render::viewCreate::call(g_owner, answer, reinterpret_cast<void*>(s.world.root), asked.data());
        uintptr_t view = 0;
        std::memcpy(&view, answer + 8, sizeof view);
        if (!finished(made, render::viewCreate::kId) || answer[0] || view + 1 <= 1) return KILN_RENDER_VIEWS_FAILED;
        // Never pass the player's view to the destructor, even as rollback of a bad answer.
        if (view == s.world.view) return KILN_RENDER_VIEWS_LAYOUT;
        Parts p, players;
        if (!parts_of(g_mem, at, view, &p) || !parts_of(g_mem, at, s.world.view, &players) ||
            p.scene == players.scene || p.state == players.state || p.root != players.root) {
            kept(s);  // there may be a scene, but we cannot safely poll or destroy it
            return KILN_RENDER_VIEWS_LAYOUT;
        }
        s.view = view;
        s.made = v;
        uint32_t reason = KILN_RENDER_VIEWS_OK;
        switch (own.result(p.scene)) {
            case Tree::own: break;
            case Tree::absent: *why = "the game made it without terrain of its own", reason = KILN_RENDER_VIEWS_FAILED; break;
            case Tree::failed: *why = "the game found no memory for its terrain", reason = KILN_RENDER_VIEWS_MEMORY; break;
            case Tree::foreign: reason = KILN_RENDER_VIEWS_LAYOUT; break;
        }
        s.committed = scenes().commit(s.ticket);
        if (s.committed && reason == KILN_RENDER_VIEWS_OK) s.content.prepare(*g_api, g_owner);
        discard = reason != KILN_RENDER_VIEWS_OK;
        return reason;
    }
    const char* separate(const Slot& s, Parts& own, Parts& players) const {
        if (s.world.epoch != world_.epoch || !parts_of(g_mem, at, s.view, &own) || !parts_of(g_mem, at, world_.view, &players))
            return "the game changed its view of the world";
        return shared(own, players);
    }
    Did join(uint32_t slot, const char** why) override {
        Slot& s = slots[slot];
        Parts own, players;
        if (!wview::reserve().joins()) return Did::later;
        if (const char* what = separate(s, own, players)) return *why = what, Did::wrong;
        alignas(16) auto with = world_.bind;
        if (!finished(render::sceneBind::call(g_owner, reinterpret_cast<void*>(own.scene), with.data()), render::sceneBind::kId))
            return *why = "the game did not join it to the world", Did::wrong;
        return Did::yes;
    }
    Did change(uint32_t slot, const KilnRenderView& v, uint32_t w, uint32_t h) override {
        Slot& s = slots[slot];
        const auto need = bytes_of(block(v, w, h)).total();
        if (need > bytes_of(block(s.made, w, h)).total() && !memory().fits(need)) return Did::later;
        if (!changeable(s.made, v)) return Did::wrong;
        Parts own, players_parts;
        if (separate(s, own, players_parts)) return Did::wrong;
        ViewQuality players;
        std::memcpy(&players, s.world.create.data() + at.asked_quality, sizeof players);
        alignas(16) const ViewQuality q = game_quality(v, w, h, players);
        ViewQuality has;
        // 1: nothing at all when these are the settings it has. Never 2: that waits for the graphics card.
        constexpr uint32_t kUnlessSame = 1;  // kiln-game-value: kept: read in client 27410447 (0xf4ee0), the bits of its last argument
        if (!g_mem.get(s.view + at.view_quality, &has) ||
            !finished(render::viewUpdate::call(g_owner, reinterpret_cast<void*>(s.view), &q, kUnlessSame), render::viewUpdate::kId))
            return Did::wrong;
        s.made = v;
        return Did::yes;
    }

    // ---- before a drawing ----
    uint32_t may_draw(uint32_t, uint64_t view, const char** why) override {
        if (const uint32_t r = wview::reserve().draws(); r != KILN_RENDER_VIEWS_OK) return r;
        if (!view || rtex::view_wanted(view)) return KILN_RENDER_VIEWS_OK;
        if (!rtex::fed(view)) *why = "its render texture ended, or shows something else now";
        return KILN_RENDER_VIEWS_TEXTURE;
    }
    Did tick(uint32_t slot, const Shot& shot, const KilnRenderView& v, int64_t elapsed_ns, const char** why) override {
        Slot& s = slots[slot];
        Parts own, players;
        int64_t told = 0;
        bool prepared = false;
        {
            const work_time::Own time(work_time::Part::views);
            if (const char* what = separate(s, own, players)) return *why = what, Did::wrong;
            // The light around the scene is an asset the game picked for the player's; the scene fetches its own copy.
            std::array<uint8_t, 16> theirs{}, has{};
            constexpr uint32_t kGuid = 4;  // kiln-game-value: kept: sigdb @second/Light: the asset's guid in the record
            const uintptr_t light = players.scene + at.scene_light + kGuid;
            if (g_mem.get(light, &theirs) && g_mem.get(own.scene + at.scene_light + kGuid, &has) && theirs != has &&
                !finished(render::sceneEnvironment::call(g_owner, reinterpret_cast<void*>(own.scene), reinterpret_cast<const void*>(light)),
                          render::sceneEnvironment::kId))
                return Did::wrong;
            const auto can_copy = render::sceneReady::call(g_owner, reinterpret_cast<void*>(own.scene));
            if (!finished(can_copy, render::sceneReady::kId)) return Did::wrong;
            s.content.cost = {};
            prepared = can_copy.value != 0;
            if (prepared && !content::guarded([&] {
                    return s.content.update(g_mem, {ticks, milliseconds}, GetTickCount64(), players.scene, own.scene, shot, v.content);
                }, faulted_call)) return *why = "the second scene changed its models", Did::wrong;
            if (!g_mem.get(uintptr_t(description), &told)) return Did::wrong;
            if (told != elapsed_ns && !g_mem.put(uintptr_t(description), elapsed_ns)) return Did::wrong;
        }
        const auto stepped_ = render::sceneTick::call(g_owner, reinterpret_cast<void*>(s.view), description);
        if (told != elapsed_ns) g_mem.put(uintptr_t(description), told);
        if (!finished(stepped_, render::sceneTick::kId)) return *why = "the game could not step its scene", Did::wrong;
        // The game advances the clock even when this check then tells it to skip the rest of the step.
        const auto ready = render::sceneReady::call(g_owner, reinterpret_cast<void*>(own.scene));
        return finished(ready, render::sceneReady::kId) && ready.value && prepared ? Did::yes : Did::later;
    }
    void touch(uint32_t slot, const Shot& shot, const KilnRenderView& v) override {
        const work_time::Own time(work_time::Part::views);
        Parts own, players;
        if (separate(slots[slot], own, players) || !own.mesher) return;
        alignas(16) const Box box = around(shot.position, reach(v));
        uint32_t left = kMostBlocks;
        for (const uint32_t which : {at.mesher_source, at.mesher_other}) {
            uintptr_t source = 0;
            if (!g_mem.get(own.mesher + which, &source) || !source) continue;
            const uint32_t levels = levels_of(g_mem, at, source, box, &left);
            for (uint32_t level = 0; level != kLevels; ++level)
                if ((levels >> level & 1) &&
                    !finished(render::terrainRequest::call(g_owner, reinterpret_cast<void*>(source), &box, level), render::terrainRequest::kId)) return;
        }
    }
    Tree3 tree(uint32_t slot) override {
        Slot& s = slots[slot];
        Tree3 t;
        Parts own, players;
        uint32_t total = 0, free = 0;
        if (separate(s, own, players) || !own.tree || !g_mem.get(own.tree + at.tree_total, &total) ||
            !g_mem.get(own.tree + at.tree_free, &free) || !g_mem.get(own.tree + at.tree_factor, &t.factor)) return t;
        // A new tree starts as coarse as it can be and the game makes it finer by about a hundredth a frame: twenty seconds and more.
        constexpr float kStart = 2;
        if (s.tree != own.tree) {
            s.tree = own.tree;
            if (t.factor > kStart && g_mem.put(own.tree + at.tree_factor, kStart)) t.factor = kStart;
        }
        t.there = true;
        t.total = total, t.free = free;
        return t;
    }
    void draw(Drawing& d) override {
        if (!call) return;
        Slot& s = slots[d.slot];
        stages::Frame frame{};
        Active active;
        // The colour image and how it is written (0, 7 and 0x400 as the game's own preview of a character); the answer's flags are at 0.
        struct alignas(16) Target {
            kpicture::Ref color;
            uint64_t none = 0;
            uint32_t convert = 0;
            uint8_t write = 7, pad[3]{};
            uint64_t use = 0x400;
        } target;
        // kiln-game-value: kept: render.view's target, read in client 27410447 (0xf7df0, 0x12dd40)
        static_assert(sizeof(Target) == 48 && offsetof(Target, convert) == 0x18 && offsetof(Target, write) == 0x1c && offsetof(Target, use) == 0x20);
        alignas(16) uint8_t answer[0x40]{};  // kiln-game-value: kept: render.view's answer, read in client 27410447 (0x12dd40): 0x38 bytes and room
        InputPatch patch(g_mem, at);
        Parts own, players;
        uintptr_t mesher = 0;
        {
            const work_time::Own time(work_time::Part::views);
            frame.scene = call->view, frame.context = call->context, frame.input = call->input, frame.target = call->target;
            if (!stages::identify(frame) || s.world.epoch != wview::reserve().epoch() || separate(s, own, players)) return;
            if (!s.content.current(g_mem, {ticks, milliseconds}, players.scene, own.scene)) return;
            ktarget::Target images;
            const char* why = nullptr;
            if (!scene_pictures::target(s.target, frame.graph, frame.number, &images, &why)) return;
            target.color = images.color;
            if (!patch.apply(uintptr_t(call->input), *d.shot, d.cut, &active.used)) return;
            if (d.hold && own.mesher) {
                if (!g_mem.put(own.state + at.state_mesher, uintptr_t{0})) return;
                mesher = own.mesher;
            }
            active.state = own.state;
            active.shot = d.shot;
            active.scale = d.scale;
            frame.kind = stages::Kind::secondary;
            d.content = s.content.cost;
            d.content.frame = frame.number;
            frame.view = d.view;
            frame.scene = reinterpret_cast<void*>(s.view);
            frame.state = own.state;
            frame.target = &target;
        }
        {
            const stages::Scope scope(&frame);
            const work_time::Drawing timing(d.view, frame, call->context);
            t_active = &active;
            next<void* (*)(void*, void*, void*, void*, void*)>(Way::view)(answer, reinterpret_cast<void*>(s.view), call->context, call->input, &target);
            t_active = nullptr;
        }
        const work_time::Own time(work_time::Part::views);
        patch.restore();
        if (mesher) g_mem.put(own.state + at.state_mesher, mesher);
        s.drawn = frame.number;
        stages::pose(frame);
        uint32_t flags = 0;
        std::memcpy(&flags, answer, sizeof flags);
        constexpr uint32_t kDrawn = 1, kFull = 0x7ff;  // kiln-game-value: kept: render.view's answer (client 27410447, 0xf7fc2 and 0x13f9e0)
        d.drawn = flags & kDrawn;
        d.full = (flags & kFull) == kFull;
        if (active.size[0]) d.used_width = active.size[0], d.used_height = active.size[1];
        else if (std::array<uint32_t, 2> full{}; g_mem.get(own.state + at.state_full, &full)) d.used_width = full[0], d.used_height = full[1];
        d.near_plane = active.used.near_plane, d.far_plane = active.used.far_plane;
        if (d.shot->tilted && active.lenses != 2 && !std::exchange(s.lens_said, true))
            logf(KILN_LOG_WARN, "render: a second view's opening reached %u of the game's 2 matrices: its picture may not meet the opening's edges", active.lenses);
    }

    // ---- its end ----
    bool past(uint32_t slot) override {
        const uint64_t drawn = slots[slot].drawn;
        if (!drawn) return true;
        KilnRenderGpuFrames clock{};
        clock.size = sizeof clock;
        return gpu_frames::query(&clock) == KILN_OK && clock.available && clock.completed >= drawn;
    }
    bool quiet(uint32_t slot) override {
        Parts p;
        if (!parts_of(g_mem, at, slots[slot].view, &p)) return false;
        const auto done = render::viewQuiet::call(g_owner, reinterpret_cast<void*>(slots[slot].view), 0);
        return finished(done, render::viewQuiet::kId) && done.value;
    }
    bool starves(uint32_t slot, uint64_t now) override {
        constexpr uint64_t kLong = 4000;
        Parts players;
        uint8_t ready = 1;
        if (!parts_of(g_mem, at, world_.view, &players) || !players.mesher || !g_mem.get(players.mesher + at.mesher_ready, &ready) || ready)
            return waits_since = 0, false;
        if (!waits_since) waits_since = now;
        return now - waits_since >= kLong && quiet(slot);
    }
    // The game's view is taken down. False: the call did not run to its end, and nobody knows what is left.
    bool let_go(Slot& s) {
        Parts p;
        if (s.view && !parts_of(g_mem, at, s.view, &p)) return false;
        if (s.view && !content::guarded([&] { return s.content.finish(g_mem, p.scene); }, faulted_call) && faulted_call) return false;
        void* view = reinterpret_cast<void*>(std::exchange(s.view, 0));
        return !view || finished(render::viewDestroy::call(g_owner, &view), render::viewDestroy::kId);
    }
    // Its scene and memory are never given to another one.
    std::array<SceneMemory::Hold, kSlots> left;
    void kept(Slot& s) {
        for (auto& l : left)
            if (!l) return l = std::move(s.memory), void(s.ticket = 0);
    }
    bool destroy(uint32_t slot) override {
        Slot& s = slots[slot];
        if (s.committed) scenes().retire(s.ticket);
        if (let_go(s)) return true;
        s.content = {};
        return false;
    }
    void no_pictures(uint32_t slot) override {
        // Even after an opaque fault the game never owns our synchronous copy buffers.
        slots[slot].content = {};
        slots[slot].target.reset();
    }
    void unreserve(uint32_t slot) override {
        Slot& s = slots[slot];
        s.memory.end();
        if (s.ticket) scenes().give(s.ticket);
        s = {};
    }

    // ---- what it costs ----
    int64_t clock_ns() override { return int64_t(milliseconds(ticks()) * 1e6); }
    float drawing_ms(uint32_t slot, uint64_t view) override {
        work = {};
        work.size = sizeof work;
        Slot& s = slots[slot];
        if (work_time::read(view, &work) != KILN_OK || work.state != KILN_WORK_READY || !work.view_frame || work.view_frame == s.timed) return -1;
        s.timed = work.view_frame;
        return work.view_gpu_ns >= 0 ? float(double(work.view_gpu_ns) / 1e6) : -1;
    }
    // From one frame to the next, less what the graphics card needs for one without this view. Next to nothing: the card sets the
    // pace itself, and there is no such time.
    float free_ms() override {
        if (work.gpu_ns < 0 || !work.frame || !(frame_ms > 0)) return -1;
        double busy = double(work.gpu_ns);
        if (work.frame == work.view_frame) {
            if (work.view_gpu_ns < 0) return -1;
            busy -= double(work.view_gpu_ns);
        }
        const float left = frame_ms - float(busy / 1e6);
        return left > frame_ms * 0.1f ? left : -1;
    }
    void frame_time() {
        const int64_t now = ticks();
        const float ms = stepped ? float(milliseconds(now - stepped)) : 0;
        stepped = now;
        if (ms > 0 && ms < 250) frame_ms = frame_ms > 0 ? frame_ms + (ms - frame_ms) * 0.05f : ms;
    }

    // ---- the render texture ----
    bool texture(KilnOwner owner, KilnHandle texture, uint64_t view) override {
        uint32_t w = 0, h = 0;
        return view ? rtex::fed(view) : rtex::texture_size(owner, texture, &w, &h);
    }
    uint32_t feed(KilnOwner owner, KilnHandle texture, uint64_t view, const char** why) override {
        const KilnResult rc = rtex::feed(owner, texture, view);
        if (rc == KILN_OK) return KILN_RENDER_VIEWS_OK;
        *why = rc == KILN_ERR_NOT_FOUND ? "its render texture ended" : "its render texture takes no pictures of the world now (RenderTexture says why)";
        return KILN_RENDER_VIEWS_TEXTURE;
    }
    void unfeed(uint64_t view) override { rtex::unfeed(view); }
    void log(int level, const char* line) override {
        logf(level > 1 ? KILN_LOG_ERROR : level > 0 ? KILN_LOG_WARN : KILN_LOG_INFO, "%s", line);
    }

};
// Never destroyed: what they hold is given back through the core, which may be gone when static objects end.
Game& g_game = *new Game;
SecondViews& views() {
    static auto& v = *new SecondViews(g_game);
    return v;
}

// ---- the game's calls ----
bool players(const void* view) {
    World w;
    return view && reserve().world(&w) && w.view == uintptr_t(view);
}
void scene_tick(void* view, const void* description) {
    next<void (*)(void*, const void*)>(Way::tick)(view, description);
    if (!players(view)) return;
    int64_t elapsed = 0;
    g_mem.get(uintptr_t(description), &elapsed);
    g_game.frame_time();
    g_game.description = description;
    views().step(GetTickCount64(), elapsed);
    g_game.description = nullptr;
}
void* scene_view(void* result, void* view, void* context, void* input, void* target) {
    // Only in the player's own call, as the game makes it: not in one of its previews, nor inside another drawing.
    if (views().armed() && !t_active && g_game.world_.view == uintptr_t(view)) {
        const auto kind = stages::view_kind();
        if (kind == stages::Kind::unknown || kind == stages::Kind::primary) {
            const Call c{result, view, context, input, target};
            g_game.call = &c;
            views().draw(GetTickCount64());
            g_game.call = nullptr;
        }
    }
    return next<void* (*)(void*, void*, void*, void*, void*)>(Way::view)(result, view, context, input, target);
}
void view_destroy(void** view) {
    uintptr_t at = 0;
    if (view && g_mem.get(uintptr_t(view), &at) && players(reinterpret_cast<const void*>(at))) views().world_ends();
    next<void (*)(void**)>(Way::destroy)(view);
}
void scene_bind(void* scene, const void* description) {
    World w;
    if (scene && reserve().world(&w) && w.scene == uintptr_t(scene)) views().world_ends();
    next<void (*)(void*, const void*)>(Way::bind)(scene, description);
}
void render_scale(void* state, float scale) {
    Active* a = t_active;
    const auto original = next<void (*)(void*, float)>(Way::scale);
    if (!a || a->state != uintptr_t(state)) return original(state, scale);
    // The game's own course, with another number: it takes the same one for the matrices that follow.
    const Places& at = g_game.at;
    g_mem.put(a->state + at.state_scale, a->scale);
    g_mem.put(a->state + at.state_scale_step, 0.f);
    original(state, a->scale);
    uint32_t parity = 0;
    if (g_mem.get(a->state + at.state_parity, &parity) && parity < 2) g_mem.get(a->state + at.state_sizes + parity * sizeof a->size, &a->size);
}
void lens(Way way, void* matrix, const void* description) {
    next<void (*)(void*, const void*)>(way)(matrix, description);
    Active* a = t_active;
    if (!a || !a->shot->tilted) return;
    LensAsked asked{};
    float m[16];
    if (g_mem.get(uintptr_t(description), &asked) && tilts(*a->shot, asked, a->used) && g_mem.get(uintptr_t(matrix), &m) && tilt(*a->shot, m) &&
        g_mem.put(uintptr_t(matrix), m)) ++a->lenses;
}
void scene_projection(void* matrix, const void* description) { lens(Way::scene_lens, matrix, description); }
void setup_projection(void* matrix, const void* description) { lens(Way::setup_lens, matrix, description); }

uint32_t Game::links(bool in, const char** why) {
    const auto* api = gf::bound();
    const auto out = [&] {
        for (Wrapped& w : g_ways)
            if (const auto h = std::exchange(w.handle, 0)) api->unsubscribe(h);
    };
    if (!in) return out(), KILN_RENDER_VIEWS_OK;
    // Without room made at the start there is nothing to wait for: the same answer as Render.ViewRoom's. A mod may ask before the
    // game's own code runs, when nobody knows yet; view_read says it then.
    KilnRenderViews room{};
    room.size = sizeof room;
    if (query(&room) == KILN_OK && !wview::reserve().armed()) {
        static char words[sizeof room.detail];
        std::memcpy(words, room.detail, sizeof words);
        *why = words;
        return room.reason ? room.reason : uint32_t(KILN_RENDER_VIEWS_NEEDS_RESTART);
    }
    if (!api || api->header.size < offsetof(KilnGateFunctionsApi, wrap_call) + sizeof api->wrap_call || !api->wrap || !api->wrap_call || !api->unsubscribe) {
        *why = "Kiln's own hooks are not there";
        return KILN_RENDER_VIEWS_UNSUPPORTED;
    }
    if (!places(why)) return KILN_RENDER_VIEWS_UNSUPPORTED;
    for (const bool there : {render::viewCreate::is_resolved(api), render::viewUpdate::is_resolved(api), render::viewDestroy::is_resolved(api),
                             render::sceneBind::is_resolved(api), render::sceneTick::is_resolved(api), render::sceneReady::is_resolved(api),
                             render::sceneEnvironment::is_resolved(api), render::terrainRequest::is_resolved(api), render::viewQuiet::is_resolved(api)})
        if (!there) return KILN_RENDER_VIEWS_UNSUPPORTED;
    KilnHookOrder order{};
    order.size = sizeof order;
    const auto wrap = [&](Way w, uint32_t id, auto fn, int32_t priority) {
        Wrapped& l = g_ways[unsigned(w)];
        order.priority = priority;
        return l.put([&](void** to, KilnHandle* h) { return api->wrap(g_owner, id, &order, reinterpret_cast<void*>(fn), to, h); });
    };
    const auto place = [&](Way w, auto call, auto fn) {
        Wrapped& l = g_ways[unsigned(w)];
        order.priority = INT32_MIN;  // the last word: what the game multiplies with
        return l.put([&](void** to, KilnHandle* h) { return decltype(call)::wrap(g_owner, &order, reinterpret_cast<void*>(fn), to, h, api); });
    };
    // The drawing: inside the stages' link (100), which knows the player's frame, and outside a clean photo's (50).
    constexpr int32_t kInsideStages = 60, kOutsideRoom = 0;
    const bool all = wrap(Way::destroy, render::viewDestroy::kStableId, &view_destroy, kOutsideRoom) &&
                     wrap(Way::bind, render::sceneBind::kStableId, &scene_bind, kOutsideRoom) &&
                     wrap(Way::scale, render::renderScale::kStableId, &render_scale, INT32_MIN) &&
                     place(Way::scene_lens, render::sceneDraw::call_sceneProjection{}, &scene_projection) &&
                     place(Way::setup_lens, render::viewSetup::call_cameraProjection{}, &setup_projection) &&
                     wrap(Way::view, render::view::kStableId, &scene_view, kInsideStages) &&
                     wrap(Way::tick, render::sceneTick::kStableId, &scene_tick, kOutsideRoom);
    if (all) return KILN_RENDER_VIEWS_OK;
    out();
    *why = "Kiln could not follow one of the calls the game draws the world with";
    return KILN_RENDER_VIEWS_UNSUPPORTED;
}

std::atomic<bool> g_accepting{false};
}  // namespace

KilnResult KILN_CALL view_set(KilnOwner owner, KilnHandle handle, const KilnRenderView* view, KilnHandle* out) try {
    if (out) *out = 0;
    if (!owner || !view || !out || view->size < offsetof(KilnRenderView, content)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_accepting.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    if (owner_gone(owner)) return KILN_ERR_REVOKED;
    uint32_t width = 0, height = 0;
    if (!rtex::texture_size(owner, view->texture, &width, &height)) return KILN_ERR_NOT_FOUND;
    KilnRenderView request{};
    std::memcpy(&request, view, view->size >= sizeof request ? sizeof request : offsetof(KilnRenderView, content));
    request.size = sizeof request;
    const KilnResult rc = views().set(owner, handle, request, width, height, out);
    const auto& c = request.content;
    static std::atomic<bool> warned{false};
    if (rc == KILN_OK && (c.objects > 256 || c.actors > 96 || c.parts > 24 || c.object_range > 160 || c.actor_range > 120) && !warned.exchange(true))
        logf(KILN_LOG_WARN, "render: a second view asks for more objects or actors than usual. It may take more frames to show them.");
    if (rc == KILN_OK && (view->features & (KILN_RENDER_VIEW_BOUNCED_LIGHT | KILN_RENDER_VIEW_WORLD_DISTANCE)) && !g_game.warned.exchange(true))
        logf(KILN_LOG_WARN, "render: a mod switched on bounced light or the world's distance field in a second view. Graphics cards have hung with them there. "
             "Without them this cannot happen");
    return rc;
} catch (...) {
    return KILN_ERR_INTERNAL;
}
KilnResult KILN_CALL view_read(KilnOwner owner, KilnHandle handle, KilnRenderViewState* out) try {
    if (out && out->size < offsetof(KilnRenderViewState, content)) return KILN_ERR_INVALID_ARGUMENT;
    if (!owner || !handle) return out ? KILN_ERR_NOT_FOUND : KILN_ERR_INVALID_ARGUMENT;
    if (!out) return views().end(owner, handle);
    const uint32_t size = out->size;
    KilnRenderViewState state{};
    const KilnResult rc = views().read(owner, handle, &state);
    if (rc != KILN_OK) return rc;
    std::memcpy(out, &state, size >= sizeof state ? sizeof state : offsetof(KilnRenderViewState, content));
    out->size = size;
    // It waits for a world: whether there can be one with a second view in it is the room's to say.
    if (rc == KILN_OK && out->state == KILN_RENDER_VIEW_WAITING && out->reason == KILN_RENDER_VIEWS_NO_WORLD) {
        KilnRenderViews room{};
        room.size = sizeof room;
        if (query(&room) == KILN_OK && (room.state == KILN_RENDER_VIEWS_OFF || room.state == KILN_RENDER_VIEWS_NONE)) {
            out->reason = room.reason ? room.reason : uint32_t(KILN_RENDER_VIEWS_NEEDS_RESTART);
            std::snprintf(out->detail, sizeof out->detail, "%s", room.reason ? room.detail : "no mod asked for room for a second view: limits.sceneViews in a content file does");
        }
    }
    return rc;
} catch (...) {
    return KILN_ERR_INTERNAL;
}

void views_count(uint32_t* open, uint32_t* live, uint32_t* objects, uint32_t* actors) {
    const auto c = views().counts();
    *open = c.open;
    *live = c.live;
    *objects = c.objects;
    *actors = c.actors;
}

void views_ready(bool cleanup) { g_accepting.store(cleanup, std::memory_order_release); }
void views_retire(KilnOwner owner) { views().retire(owner); }
void views_shutdown() {
    g_accepting.store(false, std::memory_order_release);
    views().shutdown();
}

}  // namespace kui::wview
