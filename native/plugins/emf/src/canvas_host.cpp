// SPDX-License-Identifier: MIT
// gate: binder hosted (kiln-emf: calls into kiln.map's canvases and its own private service; it writes no game memory)
// EMF v35 canvases on Kiln: canvas_set / canvas_draw on the model (canvas_model.*), the kiln.map canvases that draw the MAP
// command, and the private service kiln.emf.canvas (canvas_service.h) that gives Kiln.Ui everything else. See canvas_host.h.
//
// kiln.map canvases (docs/kiln/services/map-views-and-pan.md, "EMF canvases"): one per canvas that is not hidden and whose
// list has a MAP command (the last one counts), owned by kiln-emf's own owner and named "EMF <mod>:<id>". The rectangle is the
// EMF canvas laid out against the game's UI canvas (1080 canvas units = its height); the world bounds put the command's point at
// the centre at a[2] metres per canvas unit with the rectangle's aspect. The UI canvas's size is not given by canvas_info(0)
// (canvas 0 is the service); a canvas that was drawn reports it. Until one has, the canvases are laid out against 1920 x 1080,
// the size the game's UI starts from, and laid out again when a drawn one says otherwise.
#include "canvas_host.h"

#include <cmath>
#include <map>
#include <string>

#include "canvas_service.h"
#include "map_services.h"

namespace kemf {

namespace {

canvas::CanvasStore g_store;
CanvasSources g_src;

constexpr float kDefaultUiW = 1920.0f, kDefaultUiH = 1080.0f;

std::mutex g_map_mu;  // g_maps and what follows; held across kiln.map's canvas calls (they never call back)
struct MapSlot {
    KilnHandle handle = 0;
    canvas::MapCanvasPlan plan;
};
std::map<std::string, MapSlot> g_maps;  // by canvas id
uint32_t g_synced_gen = ~0u;
float g_ui_w = kDefaultUiW, g_ui_h = kDefaultUiH;
bool g_retry = false, g_logged_no_map = false, g_logged_off = false;

// kiln.map's table with the v5 canvas slots, or null (an older core, no map service, a dedicated server).
const KilnMapApi* map_v5() {
    const KilnMapApi* a = map_services::map();
    return a && a->header.size >= KILN_MAP_V5_SIZE && a->canvas_create && a->canvas_update && a->canvas_destroy &&
                   a->canvas_info
               ? a
               : nullptr;
}

bool canvas_map_info(const KilnMapApi* api, KilnHandle h, KilnMapCanvasInfo* info) {
    *info = KilnMapCanvasInfo{};
    info->size = sizeof *info;
    return api->canvas_info(h, info) == KILN_OK;
}

KilnMapCanvasDesc desc_of(const canvas::MapCanvasPlan& p, const std::string& name) {
    KilnMapCanvasDesc d{};
    d.size = sizeof d;
    d.display_name = kstr(name);
    d.world = KilnMapWorldBounds{p.min_x, p.min_z, p.max_x, p.max_z};
    d.clip_x = p.clip_x;
    d.clip_y = p.clip_y;
    d.clip_width = p.clip_w;
    d.clip_height = p.clip_h;
    return d;
}

void destroy_all_locked(const KilnMapApi* api) {
    if (api)
        for (auto& [id, slot] : g_maps) api->canvas_destroy(slot.handle);
    g_maps.clear();
}

// ---------------------------------------------------------------------------------------------- the service -------
const canvas::Sources make_sources(std::vector<canvas::MiniMarker>* markers, bool* markers_read, bool want_fog) {
    canvas::Sources s;
    if (want_fog && g_src.fog) {
        std::function<float(double, double)> fog;
        if (g_src.fog(&fog)) s.fog = std::move(fog);
    }
    if (g_src.markers)
        s.markers = [markers, markers_read]() -> const std::vector<canvas::MiniMarker>& {
            if (!*markers_read) {  // once per snapshot, for every canvas
                g_src.markers(markers);
                *markers_read = true;
            }
            return *markers;
        };
    if (g_src.image)
        s.image = [](uint32_t icon) {
            canvas::ImageRef r;
            KilnHandle h = 0;
            const bool known = g_src.image(icon, &h);
            r.handle = h;
            r.pending = known && !h;
            return r;
        };
    return s;
}

uint32_t KILN_CALL service_generation() { return g_store.generation(); }

KilnResult KILN_CALL service_snapshot(KilnEmfCanvasSnapshot* io) {
    if (!io || io->size < sizeof(KilnEmfCanvasSnapshot) || (io->head_capacity && !io->heads) ||
        (io->item_capacity && !io->items) || (io->text_capacity && !io->text))
        return KILN_ERR_INVALID_ARGUMENT;
    io->head_count = io->item_count = io->text_used = 0;
    const uint32_t generation = g_store.generation();  // before the view: a change in between shows at the next call
    const auto view = g_store.view();
    io->generation = generation;
    bool want_fog = false;
    for (const canvas::Canvas& c : *view)
        for (const canvas::CanvasCmd& m : c.cmds) want_fog |= m.kind == EMF_CANVAS_FOG;
    std::vector<canvas::MiniMarker> markers;
    bool markers_read = false;
    const canvas::Sources src = make_sources(&markers, &markers_read, want_fog);
    std::vector<canvas::Resolved> resolved;
    resolved.reserve(view->size());
    uint64_t items = 0, text = 0;
    for (const canvas::Canvas& c : *view) {
        resolved.push_back(canvas::resolve_canvas(c, src));
        items += resolved.back().items.size();
        for (const canvas::Item& i : resolved.back().items) text += i.text.size();
    }
    constexpr uint64_t kMax = 0xffffffffu;
    if (items > kMax || text > kMax) return KILN_ERR_INTERNAL;
    io->head_count = static_cast<uint32_t>(view->size());
    io->item_count = static_cast<uint32_t>(items);
    io->text_used = static_cast<uint32_t>(text);
    if (io->head_count > io->head_capacity || io->item_count > io->item_capacity || io->text_used > io->text_capacity)
        return KILN_ERR_BUFFER_TOO_SMALL;
    uint32_t item_at = 0, text_at = 0;
    for (size_t n = 0; n < view->size(); ++n) {
        const canvas::Canvas& c = (*view)[n];
        const canvas::Resolved& r = resolved[n];
        KilnEmfCanvasHead& h = io->heads[n];
        h = KilnEmfCanvasHead{};
        h.corner = c.spec.corner;
        h.shape = c.spec.shape;
        h.hidden = c.spec.hidden ? 1 : 0;
        h.flags = static_cast<uint8_t>((r.refresh ? uint32_t{KILN_EMF_CANVAS_REFRESH} : 0u) |
                                  (canvas::last_map(c.cmds) ? uint32_t{KILN_EMF_CANVAS_HAS_MAP} : 0u));
        h.x = c.spec.x;
        h.y = c.spec.y;
        h.w = c.spec.w;
        h.h = c.spec.h;
        h.first_item = item_at;
        h.item_count = static_cast<uint32_t>(r.items.size());
        h.after_map = r.after_map;
        for (const canvas::Item& i : r.items) {
            KilnEmfCanvasItem& o = io->items[item_at++];
            o = KilnEmfCanvasItem{};
            o.kind = static_cast<uint32_t>(i.kind);
            o.rgba = i.rgba;
            o.image = i.image;
            for (int k = 0; k < 9; ++k) o.a[k] = i.a[k];
            if (!i.text.empty()) {
                o.text_offset = text_at;
                o.text_length = static_cast<uint32_t>(i.text.size());
                std::memcpy(io->text + text_at, i.text.data(), i.text.size());
                text_at += o.text_length;
            }
        }
    }
    return KILN_OK;
}

// Our canvas that the game drew in its last UI frame: the map canvases are on the screen.
uint32_t KILN_CALL service_map_ready() {
    std::lock_guard lock(g_map_mu);
    if (g_maps.empty()) return 0;
    const KilnMapApi* api = map_v5();
    if (!api) return 0;
    KilnMapCanvasInfo info;
    for (const auto& [id, slot] : g_maps)
        if (canvas_map_info(api, slot.handle, &info) && info.state == KILN_MAP_CANVAS_DRAWN) return 1;
    return 0;
}

const KilnEmfCanvasApi g_service = {{sizeof(KilnEmfCanvasApi), KILN_EMF_CANVAS_VERSION}, &service_generation, &service_snapshot,
                                    &service_map_ready};

}  // namespace

const KilnEmfCanvasApi* canvas_service() { return &g_service; }

canvas::CanvasStore& canvas_store() { return g_store; }

void canvas_init(const CanvasSources& sources) { g_src = sources; }

// ---------------------------------------------------------------------------------------------- the API ----------
bool canvas_api_set(Mod* m, const char* id, const EmfCanvas* c) {
    if (!m) return false;
    const auto r = g_store.set(m->id, id, c);
    using R = canvas::CanvasStore::SetResult;
    switch (r) {
        case R::Ok:
        case R::Replaced:
        case R::Removed: return true;
        case R::NotFound: return false;
        default: break;
    }
    const char* why = r == R::BadId     ? "a bad id (1-48 of A-Z a-z 0-9 _ . - :)"
                      : r == R::Full    ? "32 canvases already"
                      : r == R::Taken   ? "the id is another mod's"
                                        : "bad numbers (corner 0-3, shape 0-1, w and h 8-1080)";
    refuse(m, "canvas_set", why, true);
    return false;
}

bool canvas_api_draw(Mod* m, const char* id, const EmfCanvasCmd* cmds, uint32_t count) {
    if (!m) return false;
    uint32_t kept = 0;
    return g_store.draw(m->id, id, cmds, count, &kept);
}

// ---------------------------------------------------------------------------------------------- kiln.map ----------
void canvas_client_step() {
    if (g_side == KILN_SIDE_SERVER) return;
    const uint32_t gen = g_store.generation();
    std::lock_guard lock(g_map_mu);
    const KilnMapApi* api = map_v5();
    if (!api) {
        if (!g_maps.empty()) g_maps.clear();  // the service went (a handle of it is no use)
        if (gen == g_synced_gen || g_logged_no_map) return;
        g_synced_gen = gen;
        for (const canvas::Canvas& c : *g_store.view())
            if (canvas::last_map(c.cmds) && !c.spec.hidden && !g_logged_no_map) {
                g_logged_no_map = true;
                logf(KILN_LOG_WARN, "emf: a canvas has a MAP command, but kiln.map has no canvases (v5): the map is not drawn");
            }
        return;
    }
    bool resync = gen != g_synced_gen || g_retry;
    // the UI canvas's size, from one of ours the game drew
    for (const auto& [id, slot] : g_maps) {
        KilnMapCanvasInfo info;
        if (!canvas_map_info(api, slot.handle, &info) || info.state != KILN_MAP_CANVAS_DRAWN) continue;
        if (std::isfinite(info.canvas_width) && std::isfinite(info.canvas_height) && info.canvas_width > 0 &&
            info.canvas_height > 0 && (info.canvas_width != g_ui_w || info.canvas_height != g_ui_h)) {
            g_ui_w = info.canvas_width;
            g_ui_h = info.canvas_height;
            resync = true;
        }
        break;
    }
    if (!resync) return;
    g_retry = false;
    g_synced_gen = gen;
    const auto view = g_store.view();
    std::map<std::string, std::pair<canvas::MapCanvasPlan, std::string>> want;  // canvas id -> plan, display name
    for (const canvas::Canvas& c : *view) {
        if (c.spec.hidden) continue;
        const canvas::CanvasCmd* m = canvas::last_map(c.cmds);
        if (!m) continue;
        const canvas::MapCanvasPlan plan = canvas::map_canvas_plan(c.spec, *m, g_ui_w, g_ui_h);
        if (plan.ok) want[c.id] = {plan, "EMF " + c.owner + ":" + c.id};
    }
    for (auto it = g_maps.begin(); it != g_maps.end();) {  // gone, hidden or without a MAP any more
        if (want.count(it->first)) {
            ++it;
            continue;
        }
        api->canvas_destroy(it->second.handle);
        it = g_maps.erase(it);
    }
    for (const auto& [id, w] : want) {
        const KilnMapCanvasDesc d = desc_of(w.first, w.second);
        auto it = g_maps.find(id);
        KilnResult rc = KILN_OK;
        if (it == g_maps.end()) {
            KilnHandle h = 0;
            rc = api->canvas_create(g_owner, &d, &h);
            if (rc == KILN_OK && h) g_maps[id] = MapSlot{h, w.first};
        } else if (!canvas::plan_same(it->second.plan, w.first)) {
            rc = api->canvas_update(it->second.handle, &d);
            if (rc == KILN_OK) it->second.plan = w.first;
            else if (rc == KILN_ERR_NOT_FOUND) {  // gone on kiln.map's side: made again
                g_maps.erase(it);
                g_retry = true;
            }
        }
        if (rc == KILN_ERR_UNAVAILABLE) {  // map.canvas is off for the process: asked again at the next change
            if (!g_logged_off) {
                g_logged_off = true;
                KilnMapCanvasInfo info;
                const bool known = canvas_map_info(api, 0, &info);
                logf(KILN_LOG_WARN, "emf: kiln.map's canvases are off, the MAP command of a canvas is not drawn (%s)",
                     known && info.reason[0] ? info.reason : "no reason given");
            }
            return;
        }
        if (rc != KILN_OK && rc != KILN_ERR_NOT_FOUND) {
            logf(KILN_LOG_WARN, "emf: kiln.map refused the canvas '%s' (code %u)", id.c_str(), static_cast<unsigned>(rc));
            g_retry = false;  // not asked again until the list changes
        }
    }
}

void canvas_shutdown() {
    {
        std::lock_guard lock(g_map_mu);
        destroy_all_locked(map_v5());
        g_synced_gen = ~0u;
        g_retry = g_logged_no_map = g_logged_off = false;
        g_ui_w = kDefaultUiW;
        g_ui_h = kDefaultUiH;
    }
    g_store.clear();
}

}  // namespace kemf
