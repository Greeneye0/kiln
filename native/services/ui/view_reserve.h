// SPDX-License-Identifier: MIT
// Start-up sizes and the world template from Town Portals 2.0.14, Copyright (c) 2026 GreeneyeDS.
//
// kiln.ui: room for a second view of the world, made while the game starts (since 1.0; limits.sceneViews). Pure: the game's
// memory and links come through Host; host test tests/view_reserve_test.cpp. view_room.cpp is the glue.
//
// A second view needs four things the game makes once, while it starts, sized for its own two scenes:
//   task queues   u32 in the task system's description. 32 of them; a second view takes 5 (2 for its scene, 2 for its water, 1
//                 to join the world), and a world hosted in this process leaves 3. The game reads a null pool when none is free.
//   fog tiles     three u32 in the fog pool's description: 24 x 24 x 16 for every view together. 32 is the most an axis can hold.
//   scenes        u32 in the renderer's settings. Two are the game's own. One count with the character previews (scene_ledger.h).
//   drawn views   the renderer draws nothing, without a word, once it has drawn more views in a frame than the smaller of two
//                 numbers in the same settings.
// With no request there are no new hooks. Task and fog descriptions are restored after each call. As for previews,
// renderer initialization has only an entry callback. Its caller's settings retain the chosen scene and draw counts.
//
// The world's own view is watched for one thing more: a second view is made and joined to the world from copies of what the
// game made and joined its own with, and those calls are over when a mod asks.
#pragma once
#include <algorithm>
#include <array>
#include <atomic>
#include <bit>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <utility>

#include "scene_ledger.h"
#include "services/kiln_render.h"

namespace kui::wview {

inline constexpr uint32_t kQueues = 48, kQueuesFrom = 16;  // [16, 48) becomes 48
inline constexpr uint32_t kQueuesNeeded = 5;               // scene 2, water 2, joining the world 1
inline constexpr uint32_t kScenes = 4;                     // the least the renderer needs: its own two, one preview, one view
inline constexpr uint32_t kTriedViews = 1;                 // more at a time: a warning, and what the numbers below carry
inline constexpr std::array<uint32_t, 3> kFogStock{24, 24, 16}, kFog{32, 32, 16};
// What the game makes and joins its own world view with (render/ViewCreate, render/SceneBind).
inline constexpr uint32_t kPlayersView = 0xff;             // kiln-game-value: kept: read in client 27410447 (0xf60b0), u32 at 4 of the view's description: every part
inline constexpr size_t kCreateBytes = 0xd0;               // kiln-game-value: kept: read in client 27410447, all of the description 0xf60b0 reads
inline constexpr size_t kBindBytes = 0x60;                 // kiln-game-value: kept: read in client 27410447, all of the description 0x114b40 reads

// Where the numbers lie on this build (sigdb render-view.json; view_room.cpp checks them as one set).
struct Layout {
    uint32_t task_count = 0;                           // the task system's description
    uint32_t root_tasks = 0;                           // renderer -> task system
    uint32_t queues_made = 0, queues_used = 0;         // task system
    uint32_t fog_asked = 0, fog_made = 0;              // three u32 each
    uint32_t root_scenes = 0, scenes_made = 0, scenes_live = 0; // renderer -> its scenes
    uint32_t root_limit = 0, root_counted = 0;         // renderer: the most views in a frame, the views drawn in this one
    uint32_t view_parts = 0, view_scene = 0;           // the view's description; view -> its scene
    uint32_t scene_root = 0;                           // scene -> renderer
};

enum class Link : unsigned { task_system, fog_tiles, renderer, view_create, scene_bind, view_destroy, count };

struct Host {
    virtual bool read(void* out, uintptr_t at, size_t bytes) = 0;  // guarded; false: not readable
    virtual bool write(uintptr_t at, const void* from, size_t bytes) = 0;
    // Every name, place and link this needs, checked before the first one is used. false + *why: something is not there.
    virtual bool preflight(Layout& out, const char** why) = 0;
    virtual bool attach(Link) = 0;
    virtual void detach(Link) = 0;
    // The one known hang: this graphics card with the upscaler the game uses in this scene now. false: none; *why: in words a
    // player understands.
    virtual bool device_conflict(uintptr_t scene, const char** why) = 0;
    virtual void log(int level, const char* line) = 0;
    virtual ~Host() = default;
};

// What the game made its own view of the world with. The addresses in `create` and `bind` are the game's and are good while
// `epoch` is the reserve's. Use on the renderer's thread with world changes excluded, never as a lifetime pin.
struct World {
    std::array<uint8_t, kCreateBytes> create{};
    std::array<uint8_t, kBindBytes> bind{};
    uintptr_t root = 0, view = 0, scene = 0;
    uint64_t epoch = 0;
    bool bound = false;
};

struct Numbers {
    uint32_t queues = 0, queues_used = 0, scenes = 0, live = 0, limit = 0, counted = 0;
    uint32_t queues_free() const { return queues > queues_used ? queues - queues_used : 0; }
    // The game compares before incrementing. Leave the final draw for the player's own view.
    bool draws_one_more() const { return counted < limit; }
};

struct Claim {
    Ledger::Ticket ticket = 0;  // 0: refused, `reason` says why
    uint64_t epoch = 0;
    uint32_t reason = KILN_RENDER_VIEWS_OK;
};

class Reserve {
public:
    Reserve(Host& host, Ledger& ledger) : host_(host), ledger_(ledger) {}

    // Before the game's own code runs. `views`: what the mods asked for; `allowed`: the player's setting.
    void start(uint32_t views, bool allowed) {
        requested_ = views;
        views_ = views;
        if (!views) return;  // the untouched start: no link, no read, no line
        const char* why = nullptr;
        if (!allowed) return off(KILN_RENDER_VIEWS_SWITCHED_OFF, "second views of the world are switched off in kiln.json (graphics.secondView)");
        if (!host_.preflight(layout_, &why)) return off(KILN_RENDER_VIEWS_UNSUPPORTED, why ? why : "a part of the game this needs was not found on this build");
        for (unsigned i = 0; i != unsigned(Link::count); ++i) {
            if (host_.attach(Link(i))) continue;
            while (i-- > 0) host_.detach(Link(i));
            return off(KILN_RENDER_VIEWS_UNSUPPORTED, "Kiln could not follow one of the game's start-up calls");
        }
        armed_.store(true, std::memory_order_release);
        host_.log(0, "render: a mod asked for a second view of the world (limits.sceneViews): the game starts with room for it");
        if (views > kTriedViews) {
            char line[240];
            std::snprintf(line, sizeof line, "render: limits.sceneViews asks for %u second views at a time. One is what this was tried with. "
                          "Each one costs frames. Render.ViewRoom says how many fit", views);
            host_.log(1, line);
        }
    }
    bool armed() const { return armed_.load(std::memory_order_acquire); }
    // What the mods ask for by the time the stage has run (a change that came too late counts from the next start).
    void asked_later(uint32_t views) { later_.store(views, std::memory_order_relaxed); }

    // ---- the game's calls ----
    template <class Next> void* task_system(void* allocator, void* description, Next next) {
        Held<1> held{host_};
        std::array<uint32_t, 1> count{};
        const uintptr_t at = uintptr_t(description) + layout_.task_count;
        if (armed() && description && host_.read(count.data(), at, sizeof count) && count[0] >= kQueuesFrom && count[0] < kQueues)
            held.put(at, count, {kQueues});
        return next(allocator, description);
    }
    template <class Next> void fog_tiles(void* pool, const void* description, Next next) {
        {
            Held<3> held{host_};
            std::array<uint32_t, 3> asked{};
            const uintptr_t at = uintptr_t(description) + layout_.fog_asked;
            if (armed() && description && host_.read(asked.data(), at, sizeof asked) && asked == kFogStock) held.put(at, asked, kFog);
            next(pool, description);
        }
        std::array<uint32_t, 3> made{};
        if (armed() && pool && host_.read(made.data(), uintptr_t(pool) + layout_.fog_made, sizeof made))
            fog_.store(made[0] >= kFog[0] && made[1] >= kFog[1] && made[2] >= kFog[2], std::memory_order_relaxed);
    }
    // The renderer is about to be made from the settings at `config`; the previews' own raise is done (`scenes` is what it left,
    // `previews` how many they may hold). Without a request this only opens the count.
    void renderer(uintptr_t config, uint32_t scenes_at, uint32_t limit_at, uint32_t scenes, uint32_t previews) {
        std::lock_guard lock(mu_);
        world_ = {};
        ++epoch_;
        misread_ = false;
        fog_.store(false, std::memory_order_relaxed);
        if (armed()) {
            // The scene handle uses bsr(count) and count-1 as a shift and mask (10406d, 1040e3).
            // The next word also sizes the renderer's scheduler. Read both before replacing either.
            std::array<uint32_t, 2> before{};
            const auto at = config + scenes_at;
            if (config && limit_at == scenes_at + 4 && scenes >= kStockScenes && std::has_single_bit(scenes) &&
                host_.read(before.data(), at, sizeof before) && before[0] == scenes && before[1]) {
                const uint32_t target = std::max(scenes, std::bit_ceil(kScenes - 1 + std::min(views_, kQueues / kQueuesNeeded)));
                const std::array<uint32_t, 2> after{target, std::max(before[1], target)};
                if (after != before) {
                    if (host_.write(at, after.data(), sizeof after)) scenes = target;
                    else host_.write(at, before.data(), sizeof before);
                }
            }
        }
        ledger_.opened(scenes, previews, armed() ? views_ : 0);
    }
    template <class Next> void* view_create(void* result, void* root, void* description, Next next) {
        World w{};
        uint32_t parts = 0;
        const uintptr_t d = uintptr_t(description);
        const bool players = armed() && d && root && host_.read(&parts, d + layout_.view_parts, sizeof parts) && parts == kPlayersView &&
                             host_.read(w.create.data(), d, w.create.size());
        void* answer = next(result, root, description);
        if (!players || !result) return answer;
        uint8_t code = 1;
        uintptr_t back = 0, up = 0;
        if (!host_.read(&code, uintptr_t(result), sizeof code) || code) return answer;
        w.root = uintptr_t(root);
        const bool known = pointer(uintptr_t(result) + 8, w.view) && pointer(w.view + layout_.view_scene, w.scene) &&
                           pointer(w.scene, back) && back == w.view && pointer(w.scene + layout_.scene_root, up) && up == w.root;
        {
            std::lock_guard lock(mu_);
            w.epoch = ++epoch_;
            world_ = known ? w : World{};
            misread_ = !known;
            Numbers n;
            if (known && numbers(w.root, &n)) ledger_.constrain(n.scenes);
        }
        return answer;
    }
    template <class Next> void scene_bind(void* scene, const void* description, Next next) {
        std::array<uint8_t, kBindBytes> bytes{};
        uint64_t change = 0;
        if (armed() && scene) {
            std::lock_guard lock(mu_);
            if (world_.scene == uintptr_t(scene)) {
                world_.bound = false;
                world_.epoch = change = ++epoch_;
            }
        }
        const bool read = change && description && host_.read(bytes.data(), uintptr_t(description), bytes.size());
        next(scene, description);
        if (!read) return;
        bool first = false;
        {
            std::lock_guard lock(mu_);
            if (change != world_.epoch || uintptr_t(scene) != world_.scene) return;
            world_.bind = bytes;
            world_.bound = std::any_of(bytes.begin(), bytes.end(), [](uint8_t b) { return b != 0; });  // all zero: the game lets go
            first = world_.bound && !std::exchange(said_, true);
        }
        if (first) say();
    }
    template <class Next> void view_destroy(void** view, Next next) {
        uintptr_t at = 0;
        if (armed() && view && host_.read(&at, uintptr_t(view), sizeof at) && at) {
            std::lock_guard lock(mu_);
            if (at == world_.view) world_ = {}, ++epoch_;  // before the game lets anything of it go
        }
        next(view);
    }

    // ---- for the second view (kiln.ui itself, serialized with renderer lifecycle) ----
    // The game's own view of the world, joined to it. false: there is none now.
    bool world(World* out) {
        std::lock_guard lock(mu_);
        if (!world_.view || !world_.bound) return false;
        *out = world_;
        return true;
    }
    uint64_t epoch() const {
        std::lock_guard lock(mu_);
        return epoch_;
    }
    // Room for one more view in this world, checked against what the game has now, then one scene of the count. A view that
    // is not made after all gives the ticket back; one that is commits it.
    Claim open() {
        std::lock_guard lock(mu_);
        Claim c;
        Numbers n;
        World w;
        Ledger::Counts held;
        uint32_t more = 0;
        const char* why = nullptr;
        c.reason = judge(&w, &n, &held, &more, &why);
        if (c.reason != KILN_RENDER_VIEWS_OK) return c;
        c.epoch = w.epoch;
        c.ticket = ledger_.view();
        if (!c.ticket) c.reason = KILN_RENDER_VIEWS_SCENES;
        return c;
    }
    // Right before each drawing of a second view: KILN_RENDER_VIEWS_OK, or why not in this frame. LIMIT: the game would draw
    // nothing for it, without a word. DEVICE: the player chose another upscaler since.
    uint32_t draws() {
        std::lock_guard lock(mu_);
        Numbers n;
        const char* why = nullptr;
        if (!world_.bound) return KILN_RENDER_VIEWS_NO_WORLD;
        if (host_.device_conflict(world_.view, &why)) return KILN_RENDER_VIEWS_DEVICE;
        if (!numbers(world_.root, &n)) return KILN_RENDER_VIEWS_LAYOUT;
        return n.draws_one_more() ? KILN_RENDER_VIEWS_OK : KILN_RENDER_VIEWS_LIMIT;
    }
    // Before a second view joins the world: a free queue now (freed ones come back only when the game's workers say so).
    bool joins() {
        std::lock_guard lock(mu_);
        Numbers n;
        return world_.bound && numbers(world_.root, &n) && n.queues_free() >= 1;
    }

    void read(KilnRenderViews& out) {
        std::lock_guard lock(mu_);
        const uint32_t size = out.size, later = later_.load(std::memory_order_relaxed);
        out = {};
        out.size = size;
        out.requested = requested_;
        out.next_start = later == kNotYet ? requested_ : later;
        const char* why = "";
        auto c = ledger_.counts();
        out.scenes = c.scenes;
        out.fog = fog_.load(std::memory_order_relaxed);
        if (!requested_) {
            out.reason = out.next_start ? KILN_RENDER_VIEWS_NEEDS_RESTART : KILN_RENDER_VIEWS_OK;
            if (out.next_start) why = "a mod asked for a second view after the game had started. Put it in a content file of the mod and start the game again.";
        } else if (!armed()) {
            out.state = KILN_RENDER_VIEWS_OFF;
            out.reason = off_;
            why = off_why_;
        } else {
            World w;
            Numbers n;
            uint32_t more = 0;
            out.reason = judge(&w, &n, &c, &more, &why);
            // no room for one more is nothing to report while there is one
            if (c.views() && (out.reason == KILN_RENDER_VIEWS_SCENES || out.reason == KILN_RENDER_VIEWS_QUEUES || out.reason == KILN_RENDER_VIEWS_LIMIT))
                out.reason = KILN_RENDER_VIEWS_OK;
            out.queues = n.queues;
            out.queues_used = n.queues_used;
            out.drawn_limit = n.limit;
            if (n.scenes) out.scenes = n.scenes;
            const bool waits = out.reason == KILN_RENDER_VIEWS_NO_WORLD;
            out.state = out.reason == KILN_RENDER_VIEWS_OK ? KILN_RENDER_VIEWS_READY : waits ? KILN_RENDER_VIEWS_WAITING : KILN_RENDER_VIEWS_OFF;
            out.room = out.state == KILN_RENDER_VIEWS_READY ? c.views() + more : 0;
            if (out.reason != KILN_RENDER_VIEWS_DEVICE) why = words(out.reason);
            if (out.reason == KILN_RENDER_VIEWS_OK && !out.fog) why = "there is no room for a second view's fog on this build";
        }
        out.previews = c.previews;
        out.views = c.views();
        std::snprintf(out.detail, sizeof out.detail, "%s", why ? why : "");
    }

private:
    static constexpr uint32_t kNotYet = UINT32_MAX;
    // One write into the caller's description for the length of its call.
    template <size_t N> struct Held {
        Host& host;
        uintptr_t at = 0;
        std::array<uint32_t, N> own{};
        void put(uintptr_t to, const std::array<uint32_t, N>& was, const std::array<uint32_t, N>& now) {
            at = to;
            own = was;
            if (!host.write(to, now.data(), sizeof now)) {
                if (host.write(to, was.data(), sizeof was)) at = 0;
            }
        }
        ~Held() {
            if (at) host.write(at, own.data(), sizeof own);
        }
    };

    Host& host_;
    Ledger& ledger_;
    Layout layout_{};
    uint32_t requested_ = 0, views_ = 0, off_ = KILN_RENDER_VIEWS_OK;
    const char* off_why_ = "";
    std::atomic<uint32_t> later_{kNotYet};
    std::atomic<bool> armed_{false}, fog_{false};
    mutable std::mutex mu_;  // the world's copies; never held over a call into the game
    World world_{};
    uint64_t epoch_ = 0;
    bool misread_ = false, said_ = false;

    void off(uint32_t reason, const char* why) {
        off_ = reason;
        off_why_ = why;
        char line[320];
        std::snprintf(line, sizeof line, "render: no second view of the world in this start: %s. The game starts as it always does", why);
        host_.log(1, line);
    }
    bool pointer(uintptr_t at, uintptr_t& out) { return at && host_.read(&out, at, sizeof out) && out; }
    bool numbers(uintptr_t root, Numbers* n) {
        uintptr_t tasks = 0;
        uint64_t made = 0, live = 0;
        if (!host_.read(&made, root + layout_.root_scenes + layout_.scenes_made, sizeof made) || !made || made > 4096 ||
            !host_.read(&live, root + layout_.root_scenes + layout_.scenes_live, sizeof live) || live > made) return false;
        n->scenes = uint32_t(made);
        n->live = uint32_t(live);
        return pointer(root + layout_.root_tasks, tasks) && host_.read(&n->queues, tasks + layout_.queues_made, 4) &&
               host_.read(&n->queues_used, tasks + layout_.queues_used, 4) && n->queues_used <= n->queues && n->queues <= 4096 &&
               host_.read(&n->limit, root + layout_.root_limit, 4) && n->limit && n->limit <= 4096 &&
               host_.read(&n->counted, root + layout_.root_counted, 4);
    }
    // Whether one more second view can be made now, and how many more (*more). `held`: the count it was judged with.
    uint32_t judge(World* w, Numbers* n, Ledger::Counts* held, uint32_t* more, const char** why) {
        *w = world_;
        if (!armed()) return requested_ ? off_ : uint32_t(KILN_RENDER_VIEWS_NEEDS_RESTART);
        if (misread_) return KILN_RENDER_VIEWS_LAYOUT;
        if (!w->view || !w->bound) return KILN_RENDER_VIEWS_NO_WORLD;
        if (host_.device_conflict(w->view, why)) return KILN_RENDER_VIEWS_DEVICE;
        if (!numbers(w->root, n)) return KILN_RENDER_VIEWS_LAYOUT;
        ledger_.constrain(n->scenes);
        const Ledger::Counts c = *held = ledger_.counts();
        // the game's own two, every preview and every second view, all in one frame
        const uint32_t drawn = std::max(kStockScenes + c.previews + c.active + c.retiring, n->live) + c.pending;
        const uint32_t places = n->limit + 1 > drawn ? n->limit + 1 - drawn : 0;
        if (!places) return KILN_RENDER_VIEWS_LIMIT;
        const uint32_t scenes = n->scenes < kScenes || drawn >= n->scenes || c.views() >= views_ ? 0 :
                                std::min({c.free(), views_ - c.views(), n->scenes - drawn});
        if (!scenes) return KILN_RENDER_VIEWS_SCENES;
        // a view that is being made has not taken its queues yet: they are not free for another
        const uint32_t kept = c.pending * kQueuesNeeded, queues = n->queues_free() > kept ? (n->queues_free() - kept) / kQueuesNeeded : 0;
        if (!queues) return KILN_RENDER_VIEWS_QUEUES;
        *more = std::min({places, scenes, queues});
        return KILN_RENDER_VIEWS_OK;
    }
    static const char* words(uint32_t reason) {
        switch (reason) {
        case KILN_RENDER_VIEWS_OK: return "";
        case KILN_RENDER_VIEWS_NO_WORLD: return "waiting for a world";
        case KILN_RENDER_VIEWS_SCENES: return "no more scenes are available for second views in this start";
        case KILN_RENDER_VIEWS_QUEUES: return "too few of the game's task queues are free in this world for a second view";
        case KILN_RENDER_VIEWS_LIMIT: return "the game draws no further view in a frame: as many as it allows are drawn already";
        case KILN_RENDER_VIEWS_LAYOUT: return "the game's view of the world is not laid out as Kiln knows it on this build";
        default: return "";
        }
    }
    void say() {
        KilnRenderViews v{};
        v.size = sizeof v;
        read(v);
        char line[400];
        std::snprintf(line, sizeof line,
                      "render: room for a second view of the world: %u task queue(s) (%u in use), %u scene(s) (%u with character previews), "
                      "up to %u view(s) in a frame, fog %s%s%s",
                      v.queues, v.queues_used, v.scenes, v.previews, v.drawn_limit ? v.drawn_limit + 1 : 0, v.fog ? "yes" : "no",
                      v.detail[0] ? ": " : "", v.detail);
        host_.log(0, line);
    }
};

}  // namespace kui::wview
