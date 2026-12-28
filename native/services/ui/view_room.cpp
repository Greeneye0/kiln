// SPDX-License-Identifier: MIT
// Start-up sizes and the world template from Town Portals 2.0.14, Copyright (c) 2026 GreeneyeDS.
//
// kiln.ui: room for a second view of the world in this game (view_reserve.h holds what is decided; this file is the game's
// side of it). limits.sceneViews has to be known before the game's own code runs, so kiln.ui asks the core for the one call
// there (kiln.internal.entry) and kiln-content for the number (kiln.internal.scene_views). Nothing asked: nothing is linked.
// gate: binder localRender (the renderer's own start-up numbers; client only)
// gate: raw-function each wrapper calls only the continuation supplied by kiln.gate.functions wrap
#include <windows.h>

#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <string>

#include "../../core/src/entry_internal.h"         // kiln.internal.entry: one call right before the game's own code
#include "../content/include/kiln_scene_views.h"   // kiln.internal.scene_views: limits.sceneViews, settled for this start
#include "game_functions/core.g.h"
#include "game_functions/preview.g.h"
#include "game_functions/render.g.h"
#include "second_view_setting.h"
#include "ui.h"
#include "view_room.h"

namespace kui::wview {
bool copy(void* out, const void* from, size_t bytes) {  // guarded; no object with a destructor in here
    __try {
        std::memcpy(out, from, bytes);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

namespace {
namespace gf = kiln::gate::functions;

struct Wrapped {
    KilnHandle handle = 0;
    void* next = nullptr;  // written before the wrapper can be reached; good for the life of the process
};
Wrapped g_links[unsigned(Link::count)];
template <class Fn> Fn next(Link l) { return reinterpret_cast<Fn>(g_links[unsigned(l)].next); }

void* task_system(void* allocator, void* description) {
    return reserve().task_system(allocator, description, next<void* (*)(void*, void*)>(Link::task_system));
}
void fog_tiles(void* pool, const void* description) {
    reserve().fog_tiles(pool, description, next<void (*)(void*, const void*)>(Link::fog_tiles));
}
void* view_create(void* result, void* root, void* description) {
    if (memory().creating()) return next<void* (*)(void*, void*, void*)>(Link::view_create)(result, root, description);
    return reserve().view_create(result, root, description, next<void* (*)(void*, void*, void*)>(Link::view_create));
}
void scene_bind(void* scene, const void* description) {
    reserve().scene_bind(scene, description, next<void (*)(void*, const void*)>(Link::scene_bind));
}
void view_destroy(void** view) { reserve().view_destroy(view, next<void (*)(void**)>(Link::view_destroy)); }

struct Game final : Host {
    Setting setting = Setting::automatic;

    bool read(void* out, uintptr_t at, size_t bytes) override { return at > 0xffff && copy(out, reinterpret_cast<const void*>(at), bytes); }
    bool write(uintptr_t at, const void* from, size_t bytes) override { return at > 0xffff && copy(reinterpret_cast<void*>(at), from, bytes); }

    bool preflight(Layout& out, const char** why) override {
        const auto* api = gf::bound();
        if (!api || api->header.size < offsetof(KilnGateFunctionsApi, wrap) + sizeof api->wrap || !api->wrap || !api->unsubscribe) {
            *why = "Kiln's own hooks are not there";
            return false;
        }
        if (!g_api->feature || !g_api->constant || !g_api->feature({"render.scene_views", 18})) {
            *why = "a part of the game this needs was not found on this build of the game";
            return false;
        }
        const struct { bool found; const char* why; } functions[] = {
            {gf::core::taskSystemCreate::is_resolved(api), "core.taskSystemCreate is not usable on this build of the game"},
            {gf::render::fogTilesCreate::is_resolved(api), "render.fogTilesCreate is not usable on this build of the game"},
            {gf::render::viewCreate::is_resolved(api), "render.viewCreate is not usable on this build of the game"},
            {gf::render::viewDestroy::is_resolved(api), "render.viewDestroy is not usable on this build of the game"},
            {gf::render::sceneBind::is_resolved(api), "render.sceneBind is not usable on this build of the game"},
        };
        for (const auto& f : functions)
            if (!f.found) return *why = f.why, false;
        // Every place together: none is used when one of them is not what it was found as.
        bool all = true;
        auto at = [&](const char* key, uint32_t most, uint32_t align) {
            int64_t v = -1;
            const bool good = g_api->constant({key, std::strlen(key)}, &v) == KILN_OK && v >= 0 && v < most && !(v % align);
            all &= good;
            return good ? uint32_t(v) : 0u;
        };
        constexpr uint32_t kDescription = 1024, kObject = 1u << 20;  // kiln-game-value: not a game value: the most Kiln takes for a place
        const uint32_t queues = at("views/tasks.queues", kObject, 8);
        out.task_count = at("views/tasks_asked.queues", kDescription, 4);
        out.root_tasks = at("views/root.tasks", kObject, 8);
        out.queues_used = queues + at("views/pool.used", kDescription, 4);
        out.queues_made = queues + at("views/pool.made", kDescription, 4);
        out.fog_asked = at("views/fog_asked.tiles", kDescription, 4);
        out.fog_made = at("views/fog.tiles", kDescription, 4);
        out.root_scenes = at("views/root.scenes", kObject, 8);
        out.scenes_made = at("views/scenes.made", kDescription, 8);
        out.scenes_live = at("views/scenes.live", kDescription, 8);
        out.root_limit = at("views/root.drawn_most", kObject, 4);
        out.root_counted = at("views/root.drawn", kObject, 4);
        out.view_parts = at("views/view_asked.parts", uint32_t(kCreateBytes) - 3, 4);
        out.view_scene = at("views/view.scene", kObject, 8);
        out.scene_root = at("views/scene.root", kObject, 8);
        config_scenes_ = at("preview/renderer_config.max_scenes", kDescription, 4);
        config_limit_ = at("preview/renderer_config.max_views", kDescription, 4);
        scene_view_ = at("stages/scene.view", kObject, 8);
        view_upscaler_ = at("stages/view.aa", kObject, 8);
        fsr3_ = uint8_t(at("views/upscaler.fsr3", 256, 1));
        if (!all || !fsr3_ || !out.root_tasks || !out.root_scenes || !out.root_limit || out.root_counted == out.root_limit ||
            out.queues_made == out.queues_used || out.scenes_made == out.scenes_live || !out.view_scene || !out.scene_root ||
            config_limit_ != config_scenes_ + 4) {
            *why = "the renderer's start-up numbers are not where Kiln knows them on this build of the game";
            return false;
        }
        return true;
    }

    bool attach(Link l) override {
        const auto* api = gf::bound();
        Wrapped& link = g_links[unsigned(l)];
        KilnHookOrder order{};
        order.size = sizeof order;
        order.priority = INT32_MIN;  // innermost: what the game really gets, after every mod that changes it too
        auto wrap = [&](uint32_t id, auto fn) {
            return api->wrap(g_owner, id, &order, reinterpret_cast<void*>(fn), &link.next, &link.handle) == KILN_OK;
        };
        switch (l) {
        case Link::task_system: return wrap(gf::core::taskSystemCreate::kStableId, &task_system);
        case Link::fog_tiles: return wrap(gf::render::fogTilesCreate::kStableId, &fog_tiles);
        case Link::renderer: return watch_renderer();
        case Link::view_create: return wrap(gf::render::viewCreate::kStableId, &view_create);
        case Link::scene_bind: return wrap(gf::render::sceneBind::kStableId, &scene_bind);
        case Link::view_destroy: return wrap(gf::render::viewDestroy::kStableId, &view_destroy);
        default: return false;
        }
    }
    void detach(Link l) override {
        if (l == Link::renderer) return renderer_ = {}, void();
        Wrapped& link = g_links[unsigned(l)];
        if (link.handle) gf::bound()->unsubscribe(link.handle);
        link.handle = 0;  // `next` stays: a call may still be on its way through
    }

    // The upscaler the game uses is the first byte of its record in the view; only read on the card that hung.
    bool device_conflict(uintptr_t view, const char** why) override {
        if (setting == Setting::on || !view || !card()) return false;
        uintptr_t state = 0;
        uint8_t kind = 0;
        if (!read(&state, view + scene_view_, sizeof state) || !state || !read(&kind, state + view_upscaler_, sizeof kind)) {
            *why = "Kiln could not check the upscaler on this graphics card. FSR 3 can freeze the game with a second view";
            return true;
        }
        if (kind != fsr3_) return false;
        *why = kCardHung;
        return true;
    }
    void log(int level, const char* line) override { logf(level > 0 ? KILN_LOG_WARN : KILN_LOG_INFO, "%s", line); }

private:
    uint32_t config_scenes_ = 0, config_limit_ = 0, scene_view_ = 0, view_upscaler_ = 0;
    uint8_t fsr3_ = 0;
    gf::Subscription renderer_;

    static void renderer(const gf::preview::rendererInit::tap_entry::Event& ev);
    // The character previews watch the renderer's start already; only without them this has its own.
    bool watch_renderer() {
        if (previews_watch_renderer()) return true;
        renderer_ = gf::preview::rendererInit::tap_entry::observe<&Game::renderer>(gf::bound(), g_owner, 0, 0, "views/RendererInit");
        return renderer_.status() == KILN_OK;
    }
    // Whether this is the card that hung: the one the game draws with (the overlay sees its device), else the main screen's.
    static bool card() {
        char name[256]{};
        if (vk_device_name(name, sizeof name)) return card_hung(name);
        static const bool screen = [] {
            DISPLAY_DEVICEA d{};
            d.cb = sizeof d;
            for (DWORD i = 0; EnumDisplayDevicesA(nullptr, i, &d, 0); ++i) {
                if ((d.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) && card_hung(std::string_view(d.DeviceString, strnlen(d.DeviceString, sizeof d.DeviceString))))
                    return true;
                d = {};
                d.cb = sizeof d;
            }
            return false;
        }();
        return screen;
    }
};
Game g_game;

void Game::renderer(const gf::preview::rendererInit::tap_entry::Event& ev) {
    const auto config = reinterpret_cast<uintptr_t>(ev.config);
    uint32_t scenes = 0;
    if (config && g_game.read(&scenes, config + g_game.config_scenes_, sizeof scenes))
        renderer_starts(config, g_game.config_scenes_, g_game.config_limit_, scenes, 0);
}

Setting read_setting() {
    char env[16]{}, dir[1024];
    const DWORD n = GetEnvironmentVariableA("KILN_UI_SECOND_VIEW", env, sizeof env);
    std::string text;
    try {
        size_t length = 0;
        if (g_api->path(KILN_PATH_KILN, dir, sizeof dir, &length) == KILN_OK) {
            std::ifstream in(std::filesystem::path(std::u8string(dir, dir + length)) / "kiln.json", std::ios::binary);
            if (in) text.assign(std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>());
        }
    } catch (...) {
        text.clear();
    }
    return second_view_setting(text, n > 0 && n < sizeof env ? env : nullptr);
}

std::atomic<bool> g_ready{false};
template <class Api> const Api* internal(const char* name, uint32_t version) {
    const auto* t = static_cast<const Api*>(g_api->service({name, std::strlen(name)}, version));
    return t && t->header.version == version && t->header.size >= sizeof(Api) ? t : nullptr;
}
const KilnSceneViewsApi* numbers() {
    static const auto* t = internal<KilnSceneViewsApi>(KILN_SCENE_VIEWS_SERVICE, KILN_SCENE_VIEWS_VERSION);
    return t;
}

// The last moment before the game's own code: the mods are known, nothing of the game is made.
void KILN_CALL entry(void*) {
    KilnSceneViews asked{};
    asked.size = sizeof asked;
    const auto* t = numbers();
    if (!t || t->settle(&asked) != KILN_OK) return;
    if (asked.start) {
        g_game.setting = read_setting();
        reserve().start(asked.start, g_game.setting != Setting::off);
        logf(KILN_LOG_INFO, "render: limits.sceneViews %u for this start, asked by %s", asked.start, asked.mods[0] ? asked.mods : "?");
    }
    g_ready.store(true, std::memory_order_release);
}
}  // namespace

Ledger& scenes() {
    static Ledger l;
    return l;
}
Reserve& reserve() {
    static Reserve r(g_game, scenes());
    return r;
}
void renderer_starts(uintptr_t config, uint32_t scenes_at, uint32_t limit_at, uint32_t scenes, uint32_t previews) {
    reserve().renderer(config, scenes_at, limit_at, scenes, previews);
}

void ready(const KilnApi*, KilnOwner owner) {
    const auto* before = internal<KilnEntryInternalApi>(KILN_ENTRY_INTERNAL_SERVICE, KILN_ENTRY_INTERNAL_VERSION);
    if (!before || before->before(owner, &entry, nullptr) != KILN_OK)
        logf(KILN_LOG_WARN, "render: Kiln's core did not take kiln.ui's call before the game's start: no second view of the world (limits.sceneViews)");
}

KilnResult KILN_CALL query(KilnRenderViews* out) {
    if (!out || out->size < sizeof(KilnRenderViews)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_ready.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    KilnSceneViews now{};
    now.size = sizeof now;
    if (const auto* t = numbers(); t && t->read(&now) == KILN_OK) reserve().asked_later(now.now);
    reserve().read(*out);
    memory().read(*out);
    return KILN_OK;
}

}  // namespace kui::wview
