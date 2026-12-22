// SPDX-License-Identifier: MIT
// gate: binder hosted (kiln-emf: calls into kiln.map's canvases and its own private service; it writes no game memory)
// EMF v35 canvases on Kiln: canvas_set / canvas_draw on the model (canvas_model.*), the kiln.map canvases that draw the MAP
// command, and the private service kiln.emf.canvas (canvas_service.h) that gives Kiln.Ui everything else. See canvas_host.h.
//
// kiln.map canvases (docs/kiln/services/map-views-and-pan.md, "EMF canvases"): one per canvas that is not hidden and whose
// list has a MAP command (the last one counts), owned by the calling mod's own owner (kiln-emf's for a mod that has none) and
// named "EMF <mod>:<id>". The rectangle is the EMF canvas laid out against the game's UI canvas (1080 canvas units = its
// height); the world bounds put the command's point at the centre at a[2] metres per canvas unit with the rectangle's aspect.
// The UI canvas's size is not given by canvas_info(0) (canvas 0 is the service); a canvas that was drawn reports it. Until one
// has, the canvases are laid out against 1920 x 1080, the size the game's UI starts from, and laid out again when a drawn one
// says otherwise. A rectangle that is inside the size believed but that kiln.map calls off the screen says the belief is too
// big (a window made smaller: kiln.map tells no size with that answer): the canvases are laid out against a smaller one until
// one is drawn and tells the real size.
//
// What kiln.map answers is never the mod's problem: a list stays, and the map is tried again by itself.
//  - no kiln.map, an older one or a table without one of the four functions: nothing is marked as done, the canvases are made
//    at the first step after it is there; handles kiln.map gave before are kept, for it may still have those canvases;
//  - a refusal (UNAVAILABLE while the map view or the world's session is not there, or any other): asked again when the
//    list's map changes and every five seconds;
//  - a refused update: the canvas is destroyed, for it would show the old place, and made again later;
//  - a canvas kiln.map does not know any more: made again;
//  - an owner kiln.map refuses as gone (REVOKED: its mod unloaded, kiln.map sweeps its canvases): that map ends with it, with
//    no log line and no further asking, until the canvas is set or drawn under another owner.
// One log line for each kind of trouble, again only after it was over and a minute went by.
#include "canvas_host.h"

#include <algorithm>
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
constexpr float kLeastUi = 100.0f;         // kiln.map draws on no smaller UI canvas
constexpr uint64_t kAskAgainMs = 5000;     // after a refusal
constexpr uint64_t kSettleMs = 250;        // kiln.map's answer about a rectangle is older than the rectangle until then
constexpr uint64_t kSayAgainMs = 60000;
constexpr uint32_t kNoCanvases = ~0u;      // the trouble "no kiln.map canvases" beside the KILN_ERR_* ones

// A canvas of the store that wants a map (not hidden, a MAP in its list), as the last generation read has it.
struct Wanted {
    uint32_t canvas = 0;  // its serial
    EmfCanvas spec{};
    canvas::CanvasCmd map;
    std::string name;
    KilnOwner owner = 0;  // the EMF mod's own, else kiln-emf's: kiln.map's draw limit counts the mods one by one
};
// kiln.map's canvas of one.
struct MapSlot {
    KilnHandle handle = 0;        // 0: none
    canvas::MapCanvasPlan plan;   // what it shows; without one, what was refused
    bool stale = false;           // it shows an old place or is not wanted any more, and has to go before anything else
    bool lost = false;            // kiln.map forgot it
    bool patient = false;         // not before ask_at, whatever the list says
    uint64_t ask_at = 0, laid_at = 0;  // laid_at: since when it has this rectangle
    KilnOwner owner = 0;          // the owner the above is for
    bool gone = false;            // kiln.map refused that owner as gone: no map under it
};
struct Trouble {
    bool now = false, said = false;
    uint64_t at = 0;
};

std::mutex g_map_mu;  // all below; held across kiln.map's canvas calls (they never call back)
std::vector<Wanted> g_wanted;
uint32_t g_wanted_gen = 0;        // the generation g_wanted was read at (0: no canvas was ever set)
std::map<uint32_t, MapSlot> g_maps;  // by the canvas's serial
std::map<uint32_t, Trouble> g_trouble;
float g_ui_w = kDefaultUiW, g_ui_h = kDefaultUiH;
std::atomic<bool> g_stopped{false};  // between canvas_shutdown and canvas_init

// kiln.map's table with the v5 canvas slots; null with why otherwise (an older core, no map service, a dedicated server).
const KilnMapApi* map_v5(const char** why) {
    const KilnMapApi* a = map_services::map();
    *why = !a                                                 ? "this Kiln has no kiln.map"
           : a->header.version < 4 || a->header.size < KILN_MAP_V5_SIZE ? "this Kiln's kiln.map is older than its canvases (v5)"
           : !a->canvas_create || !a->canvas_update || !a->canvas_destroy || !a->canvas_info
               ? "this Kiln's kiln.map lacks a canvas function"
               : nullptr;
    return *why ? nullptr : a;
}

bool canvas_map_info(const KilnMapApi* api, KilnHandle h, KilnMapCanvasInfo* info, KilnResult* rc = nullptr) {
    *info = KilnMapCanvasInfo{};
    info->size = sizeof *info;
    const KilnResult r = api->canvas_info(h, info);
    if (rc) *rc = r;
    return r == KILN_OK;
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

// True when this trouble is to be logged now.
bool say_locked(uint32_t what, uint64_t now) {
    Trouble& t = g_trouble[what];
    if (t.now) return false;
    t.now = true;
    if (t.said && now - t.at < kSayAgainMs) return false;
    t.said = true;
    t.at = now;
    return true;
}

// The handle goes; false while kiln.map does not let it.
bool destroy_locked(const KilnMapApi* api, MapSlot& slot) {
    if (slot.handle) {
        const KilnResult rc = api ? api->canvas_destroy(slot.handle) : KILN_ERR_UNAVAILABLE;
        if (rc != KILN_OK && rc != KILN_ERR_NOT_FOUND) {
            slot.stale = true;
            return false;
        }
    }
    slot.handle = 0;
    slot.stale = false;
    return true;
}

void read_wanted_locked() {
    const uint32_t gen = g_store.generation();  // before the view: a change in between is read at the next step
    if (gen == g_wanted_gen) return;
    g_wanted.clear();
    const auto view = g_store.view();  // held for the loop: a set or a draw on another thread lets the store's go
    for (const canvas::Canvas& c : *view) {
        const canvas::CanvasCmd* m = c.spec.hidden ? nullptr : canvas::last_map(c.cmds);
        if (m) g_wanted.push_back({c.serial, c.spec, *m, "EMF " + c.owner + ":" + c.id, c.by ? c.by : g_owner});
    }
    g_wanted_gen = gen;
}

// What kiln.map says of the canvases it has: the ones it forgot, and the size of the game's UI canvas.
void read_back_locked(const KilnMapApi* api, uint64_t now) {
    bool drawn = false, too_big = false;
    for (auto& [serial, slot] : g_maps) {
        if (!slot.handle) continue;
        KilnMapCanvasInfo info;
        KilnResult rc = KILN_OK;
        if (!canvas_map_info(api, slot.handle, &info, &rc)) {
            if (rc == KILN_ERR_NOT_FOUND) {
                slot.handle = 0;
                slot.stale = false;
                slot.lost = true;
            }
            continue;
        }
        if (slot.stale) continue;
        if (info.state == KILN_MAP_CANVAS_DRAWN) {
            if (!drawn && std::isfinite(info.canvas_width) && std::isfinite(info.canvas_height) && info.canvas_width > 0 &&
                info.canvas_height > 0) {
                g_ui_w = info.canvas_width;
                g_ui_h = info.canvas_height;
                drawn = true;
            }
        } else if (info.state == KILN_MAP_CANVAS_SKIPPED && info.why == KILN_MAP_CANVAS_WHY_OFF_SCREEN &&
                   now - slot.laid_at >= kSettleMs) {
            const canvas::MapCanvasPlan& p = slot.plan;  // a rectangle the mod itself put off the screen says nothing
            too_big |= p.clip_x < g_ui_w && p.clip_y < g_ui_h && p.clip_x + p.clip_w > 0 && p.clip_y + p.clip_h > 0;
        }
    }
    if (drawn || !too_big) return;
    if (g_ui_w > kDefaultUiW || g_ui_h > kDefaultUiH) {
        g_ui_w = std::min(g_ui_w, kDefaultUiW);
        g_ui_h = std::min(g_ui_h, kDefaultUiH);
    } else if (std::min(g_ui_w, g_ui_h) * 0.5f >= kLeastUi) {
        g_ui_w *= 0.5f;
        g_ui_h *= 0.5f;
    }
}

void refused_locked(const KilnMapApi* api, MapSlot& slot, const Wanted& w, const canvas::MapCanvasPlan& plan, KilnResult rc,
                    uint64_t now) {
    slot.plan = plan;
    slot.ask_at = now + kAskAgainMs;
    if (!say_locked(static_cast<uint32_t>(rc), now)) return;
    KilnMapCanvasInfo info;
    const bool known = rc == KILN_ERR_UNAVAILABLE && canvas_map_info(api, 0, &info) && info.reason[0];
    logf(KILN_LOG_WARN, "emf: kiln.map does not draw the map of the canvas '%s' now (%s%scode %u); its list is kept and asked again",
         w.name.c_str(), known ? info.reason : "", known ? ", " : "", static_cast<unsigned>(rc));
}

// kiln.map refuses the owner: the mod is unloading or gone, and its map goes with it. Nothing to say or to ask again.
void gone_locked(const KilnMapApi* api, MapSlot& slot, uint64_t now) {
    slot.gone = true;
    if (!destroy_locked(api, slot)) slot.ask_at = now + kAskAgainMs;
}

// One canvas's map as the list has it now.
void place_locked(const KilnMapApi* api, MapSlot& slot, const Wanted& w, uint64_t now) {
    if (slot.owner != w.owner) {  // a new slot, or the mod came back under another owner: what the old one had goes first
        if (slot.stale && now < slot.ask_at) return;
        if (!destroy_locked(api, slot)) {
            slot.ask_at = now + kAskAgainMs;
            return;
        }
        slot = MapSlot{};
        slot.owner = w.owner;
    }
    if (slot.gone) {
        if (slot.handle && now >= slot.ask_at && !destroy_locked(api, slot)) slot.ask_at = now + kAskAgainMs;
        return;
    }
    const canvas::MapCanvasPlan plan = canvas::map_canvas_plan(w.spec, w.map, g_ui_w, g_ui_h);
    if (slot.handle && !slot.stale) {
        if (canvas::plan_same(slot.plan, plan)) return;
        const KilnMapCanvasDesc d = desc_of(plan, w.name);
        const KilnResult rc = api->canvas_update(slot.handle, &d);
        if (rc == KILN_OK) {
            const canvas::MapCanvasPlan& old = slot.plan;  // a map that only moves under its rectangle keeps the clock
            if (old.clip_x != plan.clip_x || old.clip_y != plan.clip_y || old.clip_w != plan.clip_w || old.clip_h != plan.clip_h)
                slot.laid_at = now;
            slot.plan = plan;
            return;
        }
        if (rc == KILN_ERR_REVOKED) return gone_locked(api, slot, now);
        if (rc != KILN_ERR_NOT_FOUND) {
            refused_locked(api, slot, w, plan, rc, now);
            slot.patient = true;
            destroy_locked(api, slot);
            return;
        }
        slot.handle = 0;
        slot.lost = true;
    }
    if (now < slot.ask_at && (slot.patient || slot.stale || canvas::plan_same(slot.plan, plan))) return;
    if (slot.stale && !destroy_locked(api, slot)) {
        slot.ask_at = now + kAskAgainMs;
        return;
    }
    const KilnMapCanvasDesc d = desc_of(plan, w.name);
    KilnHandle h = 0;
    KilnResult rc = api->canvas_create(w.owner, &d, &h);
    if (rc == KILN_ERR_REVOKED) return gone_locked(api, slot, now);
    if (rc == KILN_OK && !h) rc = KILN_ERR_INTERNAL;
    if (rc != KILN_OK) {
        refused_locked(api, slot, w, plan, rc, now);
        slot.patient = false;
        return;
    }
    slot.handle = h;
    slot.plan = plan;
    slot.laid_at = now;
    slot.patient = slot.lost;  // one that kiln.map forgets every time is not made again every step
    slot.ask_at = slot.lost ? now + kAskAgainMs : 0;
    slot.lost = false;
    for (auto& [what, trouble] : g_trouble) trouble.now = false;
}

// Every map canvas goes; what kiln.map does not let go is destroyed when it can be asked again.
void destroy_all_locked() {
    const char* why = nullptr;
    const KilnMapApi* api = map_v5(&why);
    for (auto it = g_maps.begin(); it != g_maps.end();) it = destroy_locked(api, it->second) ? g_maps.erase(it) : std::next(it);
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
        if (!c.spec.hidden)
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
        h.canvas = c.serial;
        for (const canvas::Item& i : r.items) {
            KilnEmfCanvasItem& o = io->items[item_at++];
            o = KilnEmfCanvasItem{};
            o.kind = static_cast<uint32_t>(i.kind);
            o.rgba = i.rgba;
            o.image = i.image;
            o.flags = i.round ? uint32_t{KILN_EMF_ITEM_ROUND} : 0u;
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

uint32_t KILN_CALL service_map_ready(uint32_t canvas) {
    std::lock_guard lock(g_map_mu);
    const auto it = g_maps.find(canvas);
    if (it == g_maps.end() || !it->second.handle || it->second.stale) return 0;
    const char* why = nullptr;
    const KilnMapApi* api = map_v5(&why);
    KilnMapCanvasInfo info;
    return api && canvas_map_info(api, it->second.handle, &info) && info.state == KILN_MAP_CANVAS_DRAWN ? 1 : 0;
}

const KilnEmfCanvasApi g_service = {{sizeof(KilnEmfCanvasApi), KILN_EMF_CANVAS_VERSION}, &service_generation, &service_snapshot,
                                    &service_map_ready};

}  // namespace

const KilnEmfCanvasApi* canvas_service() { return &g_service; }

canvas::CanvasStore& canvas_store() { return g_store; }

void canvas_init(const CanvasSources& sources) {
    g_src = sources;
    g_stopped.store(false);
}

// ---------------------------------------------------------------------------------------------- the API ----------
bool canvas_api_set(Mod* m, const char* id, const EmfCanvas* c) {
    if (!m || g_stopped.load()) return false;
    const auto r = g_store.set(m->id, id, c, owner_for(m));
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
    if (!m || g_stopped.load()) return false;
    uint32_t kept = 0;
    return g_store.draw(m->id, id, cmds, count, &kept, owner_for(m));
}

// ---------------------------------------------------------------------------------------------- kiln.map ----------
void canvas_client_step() {
    if (g_side == KILN_SIDE_SERVER) return;
    std::lock_guard lock(g_map_mu);
    if (g_stopped.load()) return;
    read_wanted_locked();
    if (g_wanted.empty() && g_maps.empty()) return;
    const uint64_t now = now_ms();
    const char* why = nullptr;
    const KilnMapApi* api = map_v5(&why);
    if (!api) {
        if (!g_wanted.empty() && say_locked(kNoCanvases, now))
            logf(KILN_LOG_WARN, "emf: the MAP of the canvas '%s' is not drawn: %s. Its list is kept, the rest of it is drawn",
                 g_wanted.front().name.c_str(), why);
        return;
    }
    g_trouble[kNoCanvases].now = false;
    for (auto it = g_maps.begin(); it != g_maps.end();) {  // gone, hidden or without a MAP any more
        MapSlot& slot = it->second;
        const bool wanted = std::any_of(g_wanted.begin(), g_wanted.end(), [&](const Wanted& w) { return w.canvas == it->first; });
        if (wanted || (slot.stale && now < slot.ask_at)) {
            ++it;
        } else if (destroy_locked(api, slot)) {
            it = g_maps.erase(it);
        } else {
            slot.ask_at = now + kAskAgainMs;
            ++it;
        }
    }
    read_back_locked(api, now);
    for (const Wanted& w : g_wanted) place_locked(api, g_maps[w.canvas], w, now);
}

void canvas_world_stopping(uint8_t kind) {
    if (kind != KILN_WORLD_CLIENT || g_side == KILN_SIDE_SERVER) return;
    {
        std::lock_guard lock(g_map_mu);
        destroy_all_locked();
    }
    g_store.touch();
}

void canvas_shutdown() {
    g_stopped.store(true);
    {
        std::lock_guard lock(g_map_mu);
        destroy_all_locked();
        g_maps.clear();  // one that would not go is taken with its owner (a mod's goes with kiln-emf's)
        g_wanted.clear();
        g_trouble.clear();
        g_ui_w = kDefaultUiW;
        g_ui_h = kDefaultUiH;
    }
    g_store.clear();
}

}  // namespace kemf
