// SPDX-License-Identifier: MIT
// Acceptance fixture of the EMF canvas contract (dev.33 lane atlas, ask P; docs/kiln/services/map-views-and-pan.md
// "EMF canvases"), included by ui_map_test.cpp after ui_map_canvas_test.inc (its fake game UI). The adapter here is a
// TEST DOUBLE, not EMF's: the real one (EMF v35 canvas_set / canvas_draw in native/plugins/emf) is Maskinen's to build on
// kiln.map v5. It uses EMF's own public types (emf_api.h, read only) and shows the mapping the contract fixes:
//   - one Kiln canvas per (EMF mod, canvas id) whose drawing has a MAP command; all owned by the EMF plugin's KilnOwner
//   - EmfCanvas x, y, w, h (units of a 1080-high screen, from `corner`) -> UI units: k = UI canvas height / 1080, the
//     screen EMF_W = UI canvas width / k wide; TOP_RIGHT x0 = EMF_W - x - w, BOTTOM_* y0 = 1080 - y - h
//   - MAP a[0..1] world x, z at the canvas centre, a[2] metres per canvas unit -> world bounds centre +- (w, h) * a[2] / 2:
//     the bounds have the canvas's own aspect, so Kiln's contain scale fills it exactly (units_per_metre = k / a[2])
//   - hidden -> KILN_MAP_CANVAS_HIDDEN; a NULL canvas or a list without MAP -> canvas_destroy; a mod unloaded -> its gone
//   - shape CIRCLE: Kiln's producer clips to the rectangle only (EMF's own rule: the game's map is not cut to a circle)
//   - no kiln.map v5 (header.size < KILN_MAP_V5_SIZE) or map.canvas off: the MAP command is unsupported (false)
// What the double checks against Kiln is the producer: the rectangle, the scale and the bounds it draws.
#include "../../plugins/emf/include/emf/emf_api.h"

namespace emfc {

struct Adapter {
    const KilnMapApi* map = nullptr;
    KilnOwner plugin = 77;  // the EMF plugin's own owner (every EMF mod's canvases)
    // Snapshot values only. No painting, image loading or overlay adapter in the fixture.
    struct Overlay {
        EmfCanvasCmd value;
        std::string text;
    };
    struct Entry {
        EmfCanvas c{};
        std::vector<Overlay> overlay;
        bool has_map = false;
        float a[3] = {};
        KilnHandle h = 0;
    };
    std::map<std::pair<int, std::string>, Entry> canvases;  // (EMF mod, canvas id)

    bool backend() const {
        return map && map->header.version >= 4 && map->header.size >= KILN_MAP_V5_SIZE && map->canvas_create &&
               map->canvas_update && map->canvas_destroy && map->canvas_info;
    }
    static bool id_ok(const char* id) {
        const size_t n = id ? std::strlen(id) : 0;
        if (n < 1 || n > 48) return false;
        for (size_t i = 0; i < n; ++i) {
            const char ch = id[i];
            if (!((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_' ||
                  ch == '.' || ch == '-' || ch == ':'))
                return false;
        }
        return true;
    }
    static bool numbers_ok(const EmfCanvas& c) {
        return c.size >= sizeof(EmfCanvas) && c.corner <= EMF_CANVAS_BOTTOM_RIGHT && c.shape <= EMF_CANVAS_CIRCLE &&
               std::isfinite(c.x) && std::isfinite(c.y) && std::isfinite(c.w) && std::isfinite(c.h) && c.w >= 8 &&
               c.w <= 1080 && c.h >= 8 && c.h <= 1080;
    }
    // The UI canvas (UI units) from Kiln: canvas_info(0) has no size; a drawn canvas has it. 1920 x 1080 until known.
    void ui_canvas(float* w, float* h) const {
        *w = 1920, *h = 1080;
        for (const auto& [key, e] : canvases) {
            if (!e.h) continue;
            KilnMapCanvasInfo i{};
            i.size = sizeof i;
            if (map->canvas_info(e.h, &i) == KILN_OK && i.size >= sizeof i &&
                i.state == KILN_MAP_CANVAS_DRAWN && !i.why && !i.reason[0] &&
                std::isfinite(i.canvas_width) && std::isfinite(i.canvas_height) &&
                i.canvas_width > 0 && i.canvas_height > 0) {
                *w = i.canvas_width, *h = i.canvas_height;
                return;
            }
        }
    }
    static void rect_ui(const EmfCanvas& c, float cw, float ch, float out[4]) {
        const float k = ch / 1080.0f, emf_w = cw / k;
        const bool right = c.corner == EMF_CANVAS_TOP_RIGHT || c.corner == EMF_CANVAS_BOTTOM_RIGHT;
        const bool bottom = c.corner == EMF_CANVAS_BOTTOM_LEFT || c.corner == EMF_CANVAS_BOTTOM_RIGHT;
        const float x0 = right ? emf_w - c.x - c.w : c.x, y0 = bottom ? 1080.0f - c.y - c.h : c.y;
        out[0] = x0 * k, out[1] = y0 * k, out[2] = c.w * k, out[3] = c.h * k;
    }
    static KilnMapWorldBounds world_of(const EmfCanvas& c, const float a[3]) {
        const double hw = 0.5 * c.w * a[2], hd = 0.5 * c.h * a[2];
        return {a[0] - hw, a[1] - hd, a[0] + hw, a[1] + hd};
    }
    bool release(Entry& e) {
        if (!e.h) return true;
        if (!backend()) return false;
        const auto rc = map->canvas_destroy(e.h);
        if (rc != KILN_OK && rc != KILN_ERR_NOT_FOUND) return false;
        e.h = 0;
        return true;
    }
    // Kiln's canvas for an entry: made, changed or ended to match it. False leaves the old snapshot intact.
    bool sync(int mod, const std::string& id, Entry& e) {
        if (!e.has_map) return release(e);
        if (!backend()) return false;
        float cw = 0, ch = 0;
        ui_canvas(&cw, &ch);
        float r[4];
        rect_ui(e.c, cw, ch, r);
        const std::string name = "EMF " + std::to_string(mod) + ":" + id;
        KilnMapCanvasDesc d{};
        d.size = sizeof d;
        d.flags = e.c.hidden ? uint32_t{KILN_MAP_CANVAS_HIDDEN} : 0u;
        d.display_name = KilnStr{name.data(), name.size()};
        d.world = world_of(e.c, e.a);
        d.clip_x = r[0], d.clip_y = r[1], d.clip_width = r[2], d.clip_height = r[3];
        if (e.h) return map->canvas_update(e.h, &d) == KILN_OK;
        return map->canvas_create(plugin, &d, &e.h) == KILN_OK && e.h != 0;
    }
    // EMF v35 canvas_set (per mod): an id again changes it; NULL removes it; false on a bad id or bad numbers.
    bool canvas_set(int mod, const char* id, const EmfCanvas* c) {
        if (!id_ok(id)) return false;
        const auto key = std::make_pair(mod, std::string(id));
        if (!c) {
            const auto it = canvases.find(key);
            if (it == canvases.end() || !release(it->second)) return false;
            canvases.erase(it);
            return true;
        }
        if (!numbers_ok(*c)) return false;
        const auto it = canvases.find(key);
        if (it == canvases.end()) {
            size_t count = 0;
            for (const auto& item : canvases)
                if (item.first.first == mod) ++count;
            if (count >= 32) return false;
        }
        Entry e = it == canvases.end() ? Entry{} : it->second;
        e.c = *c;
        if (!sync(mod, key.second, e)) return false;
        canvases[key] = e;
        return true;
    }
    // EMF v35 canvas_draw: the last MAP command with good numbers decides the map; false for an unknown canvas, or a
    // MAP command where Kiln cannot draw one.
    bool canvas_draw(int mod, const char* id, const EmfCanvasCmd* cmds, uint32_t count) {
        const auto it = canvases.find(std::make_pair(mod, std::string(id ? id : "")));
        if (it == canvases.end() || (!cmds && count)) return false;
        Entry e{};
        e.c = it->second.c;
        e.h = it->second.h;
        for (uint32_t i = 0; i < count && i < 2048; ++i) {
            const EmfCanvasCmd& m = cmds[i];
            // Only the operands specified by emf_api.h belong to the command.
            constexpr int operands[] = {0, 5, 4, 5, 6, 3, 9, 3, 3, 3};
            if (m.kind < EMF_CANVAS_RECT_CMD || m.kind > EMF_CANVAS_MAP) continue;
            if (!std::all_of(m.a, m.a + operands[m.kind], [](float v) { return std::isfinite(v); })) continue;
            if (m.kind >= EMF_CANVAS_FOG && !(m.a[2] > 0)) continue;
            if (m.kind != EMF_CANVAS_MAP) {
                Overlay item{m, {}};
                if (m.kind == EMF_CANVAS_TEXT && m.s) item.text = m.s;
                item.value.s = nullptr;
                e.overlay.push_back(std::move(item));
                continue;
            }
            e.has_map = true;
            std::memcpy(e.a, m.a, sizeof e.a);
        }
        if (!sync(mod, it->first.second, e)) return false;
        it->second = std::move(e);
        return true;
    }
    bool clear(const int* mod) {
        bool ok = true;
        for (auto it = canvases.begin(); it != canvases.end();) {
            if (mod && it->first.first != *mod) {
                ++it;
                continue;
            }
            if (!release(it->second)) ok = false;
            it = canvases.erase(it);  // never replay an old world's snapshot
        }
        return ok;  // a failed release needs the plugin owner's native sweep
    }
    bool world_ended() { return clear(nullptr); }
    bool mod_unloaded(int mod) { return clear(&mod); }
};

std::pair<int, std::string> K(int mod, const char* id) { return {mod, id}; }

EmfCanvas canvas(float x, float y, float w, float h, uint8_t corner = EMF_CANVAS_TOP_LEFT, uint8_t hidden = 0,
                 uint8_t shape = EMF_CANVAS_RECT) {
    EmfCanvas c{};
    c.size = sizeof c;
    c.corner = corner, c.shape = shape, c.hidden = hidden;
    c.x = x, c.y = y, c.w = w, c.h = h;
    return c;
}
EmfCanvasCmd map_cmd(float x, float z, float mpu) {
    EmfCanvasCmd m{};
    m.kind = EMF_CANVAS_MAP;
    m.a[0] = x, m.a[1] = z, m.a[2] = mpu;
    return m;
}

// Acceptance vectors for the overlay owner. A circular panel restricts FOG and MARKERS only.
// Test point inclusion in canvas units. Actual fog-cell and icon geometry must be masked at the edge.
bool overlay_point(const EmfCanvas& panel, uint8_t kind, uint32_t marker_flags, float x, float y) {
    if (kind == EMF_CANVAS_MARKERS && !(marker_flags & EMF_MARKER_MINIMAP)) return false;
    if (x < 0 || y < 0 || x > panel.w || y > panel.h) return false;
    if (panel.shape != EMF_CANVAS_CIRCLE || (kind != EMF_CANVAS_FOG && kind != EMF_CANVAS_MARKERS)) return true;
    return std::hypot(x - panel.w / 2, y - panel.h / 2) <= std::min(panel.w, panel.h) / 2;
}

void contract() {
    cnv::reset();
    FakeGame g;
    Adapter ad;
    ad.map = map_table();
    // mod 1's minimap: 260 x 260 units, 20 from the top-right corner, 4 m a unit round (3000, 4000)
    const EmfCanvas mini = canvas(20, 20, 260, 260, EMF_CANVAS_TOP_RIGHT);
    CHECK(ad.canvas_set(1, "mini", &mini), "EMF canvas_set: a canvas (no Kiln canvas before a MAP command)");
    CHECK(cnv::info(0).canvases == 0, "no MAP command yet: no Kiln canvas");
    EmfCanvasCmd cmds[2] = {map_cmd(3000, 4000, 4), {}};
    cmds[1].kind = EMF_CANVAS_RECT_CMD;  // an overlay command: EMF's own, not Kiln's
    CHECK(ad.canvas_draw(1, "mini", cmds, 2), "canvas_draw with MAP: Kiln's canvas made");
    fake::tick();
    cnv::frame(g);
    const Adapter::Entry& e = ad.canvases[K(1, "mini")];
    KilnMapCanvasInfo i = cnv::info(e.h);
    CHECK(i.state == KILN_MAP_CANVAS_DRAWN && std::string(i.display_name) == "EMF 1:mini", "the Kiln canvas draws");
    CHECK(cnv::near(i.clip_x, 1920 - 20 - 260) && cnv::near(i.clip_y, 20) && cnv::near(i.clip_width, 260),
          "TOP_RIGHT: x measured from the right edge (UI canvas 1920 x 1080: k = 1)");
    CHECK(cnv::near(i.units_per_metre, 0.25) && cnv::near(i.visible.min_x, 3000 - 520) &&
              cnv::near(i.visible.max_x, 3000 + 520) && cnv::near(i.visible.min_z, 4000 - 520) &&
              cnv::near(i.visible.max_z, 4000 + 520),
          "MAP's centre and metres a unit: the bounds have the canvas's aspect, drawn exactly (0.25 units a metre)");
    CHECK(cnv::drawn.size() == 1 && cnv::near(cnv::drawn[0].zoom, 0.25) &&
              cnv::near(cnv::drawn[0].rect[0], (1640 + 130) - 3000 * 0.25, 1e-2),
          "the game's map drawn at that scale, (3000, 4000) at the canvas's middle");

    // the same id from another mod: its own canvas; one mod's change leaves the other's
    const EmfCanvas other = canvas(10, 10, 100, 100, EMF_CANVAS_BOTTOM_LEFT);
    CHECK(ad.canvas_set(2, "mini", &other), "mod 2: the same id");
    EmfCanvasCmd m2 = map_cmd(100, 100, 10);
    CHECK(ad.canvas_draw(2, "mini", &m2, 1) && ad.canvases[K(2, "mini")].h != e.h, "isolated: another Kiln canvas");
    cnv::frame(g);
    KilnMapCanvasInfo i2 = cnv::info(ad.canvases[K(2, "mini")].h);
    CHECK(cnv::near(i2.clip_x, 10) && cnv::near(i2.clip_y, 1080 - 10 - 100) && cnv::info(e.h).clip_x == i.clip_x,
          "BOTTOM_LEFT: y from the bottom; mod 1's canvas unchanged");

    // replace: set again moves it (the same Kiln canvas); a new MAP centre (the player moved) changes the world
    const KilnHandle before = e.h;
    const EmfCanvas moved = canvas(40, 20, 260, 260, EMF_CANVAS_TOP_RIGHT);
    EmfCanvasCmd step = map_cmd(3100, 4000, 4);
    CHECK(ad.canvas_set(1, "mini", &moved) && ad.canvas_draw(1, "mini", &step, 1) && ad.canvases[K(1, "mini")].h == before,
          "replace: the same Kiln canvas is updated");
    cnv::frame(g);
    i = cnv::info(before);
    CHECK(cnv::near(i.clip_x, 1920 - 40 - 260) && cnv::near(i.visible.min_x, 3100 - 520), "moved and re-centred next frame");

    char label[] = "Caf\xc3\xa9";
    EmfCanvasCmd mixed[] = {{}, m2, {}, step, {}};
    mixed[0].kind = EMF_CANVAS_TEXT;
    mixed[0].s = label;
    mixed[0].a[2] = 16;
    mixed[2].kind = EMF_CANVAS_IMAGE;
    mixed[2].image = 73;
    mixed[2].a[2] = mixed[2].a[3] = 24;
    mixed[4].kind = EMF_CANVAS_LINE;
    mixed[4].a[3] = NAN;
    CHECK(ad.canvas_draw(1, "mini", mixed, 5), "replace the drawing with interleaved overlay and MAP commands");
    label[0] = '?';
    mixed[2].image = 0;
    CHECK(e.overlay.size() == 2 && e.overlay[0].value.kind == EMF_CANVAS_TEXT && !e.overlay[0].value.s &&
              e.overlay[0].text == "Caf\xc3\xa9" && e.overlay[1].value.image == 73 && e.a[0] == 3100,
          "ordered overlays own their UTF-8 and image id, skip invalid coordinates and retain the last MAP");
    EmfCanvasCmd sequence[] = {map_cmd(100, 100, 10), step, map_cmd(NAN, 0, 4)};
    CHECK(ad.canvas_draw(1, "mini", sequence, 3) && e.overlay.empty(), "the last usable MAP wins and replaces overlays");
    sequence[1].a[0] = 0;
    EmfCanvasCmd huge = map_cmd(1e9f, 4000, 4);
    const EmfCanvas outside = canvas(1e9f, 0, 260, 260);
    CHECK(!ad.canvas_draw(1, "mini", nullptr, 1) && !ad.canvas_draw(1, "mini", &huge, 1) &&
              !ad.canvas_set(1, "mini", &outside) && e.a[0] == 3100 && e.c.x == 40 && e.h == before,
          "keep a copy of the last accepted commands and rectangle across refused replacements");

    // hidden
    const EmfCanvas hid = canvas(40, 20, 260, 260, EMF_CANVAS_TOP_RIGHT, 1);
    CHECK(ad.canvas_set(1, "mini", &hid), "hidden");
    cnv::frame(g);
    CHECK(cnv::info(before).state == KILN_MAP_CANVAS_SKIPPED && cnv::info(before).why == KILN_MAP_CANVAS_WHY_HIDDEN,
          "EmfCanvas.hidden -> KILN_MAP_CANVAS_HIDDEN (kept, not drawn)");
    FakeGame::put(g.sys, 0x54, 3440.0f);
    FakeGame::put(g.sys, 0x58, 1440.0f);
    cnv::frame(g);
    float width = 0, height = 0;
    ad.ui_canvas(&width, &height);
    CHECK(width == 3440 && height == 1440,
          "a hidden panel's last size cannot mask the live size of another panel after resize");
    FakeGame::put(g.sys, 0x54, 1920.0f);
    FakeGame::put(g.sys, 0x58, 1080.0f);
    cnv::frame(g);

    // a circle: accepted, drawn as its rectangle (the producer does not claim circular clipping)
    const EmfCanvas round = canvas(40, 20, 260, 260, EMF_CANVAS_TOP_RIGHT, 0, EMF_CANVAS_CIRCLE);
    CHECK(ad.canvas_set(1, "mini", &round), "a circle canvas");
    CHECK(overlay_point(round, EMF_CANVAS_MARKERS, EMF_MARKER_MINIMAP | EMF_MARKER_WORLD, 130, 130) &&
              !overlay_point(round, EMF_CANVAS_MARKERS, EMF_MARKER_GAME_MAP, 130, 130) &&
              !overlay_point(round, EMF_CANVAS_MARKERS, EMF_MARKER_MINIMAP, 1, 1) &&
              !overlay_point(round, EMF_CANVAS_FOG, 0, 1, 1) && overlay_point(round, EMF_CANVAS_MAP, 0, 1, 1) &&
              overlay_point(round, EMF_CANVAS_RECT_CMD, 0, 1, 1) && !overlay_point(round, EMF_CANVAS_MAP, 0, -1, 1),
          "overlay contract: minimap flag required, circular corners exclude fog and markers only");
    float wide[4];
    Adapter::rect_ui(round, 3440, 1440, wide);
    CHECK(cnv::near(wide[0], 3040, 1e-3) && cnv::near(wide[1], 20 * 1440.0 / 1080, 1e-3),
          "ultrawide UI units use the real height and width");
    cnv::drawn.clear();
    cnv::frame(g);
    CHECK(!cnv::drawn.empty() && cnv::drawn[0].clip[2] == 260 && cnv::drawn[0].clip[3] == 260,
          "a circle's map is clipped to its rectangle (EMF's rule for the game's map: paint the corners)");

    // invalid numbers and ids change nothing
    const EmfCanvas tiny = canvas(0, 0, 4, 260), nanc = canvas(NAN, 0, 100, 100);
    EmfCanvasCmd badmap = map_cmd(3000, 4000, -1);
    CHECK(!ad.canvas_set(1, "mini", &tiny) && !ad.canvas_set(1, "mini", &nanc) && !ad.canvas_set(1, "bad id", &mini) &&
              !ad.canvas_set(1, "", &mini) && cnv::info(before).clip_width == 260,
          "bad numbers or a bad id: false, the canvas as it was");
    CHECK(ad.canvas_draw(1, "mini", &badmap, 1), "a MAP command with bad numbers is left out: no map (the Kiln canvas ends)");
    KilnResult rc;
    cnv::info(before, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND && ad.canvases[K(1, "mini")].h == 0, "the list without a usable MAP ended Kiln's canvas");
    CHECK(!ad.canvas_draw(1, "nope", &step, 1), "canvas_draw on an unknown canvas: false");

    // remove by NULL; a mod unloaded
    CHECK(ad.canvas_draw(1, "mini", &step, 1) && ad.canvas_set(1, "mini", nullptr) && !ad.canvas_draw(1, "mini", &step, 1),
          "NULL removes the canvas (and its Kiln canvas)");
    const KilnHandle h2 = ad.canvases[K(2, "mini")].h;
    ad.mod_unloaded(2);
    cnv::info(h2, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND && cnv::info(0).canvases == 0, "a mod unloaded: its Kiln canvases are gone");

    for (int n = 0; n < 32; ++n)
        CHECK(ad.canvas_set(1, std::to_string(n).c_str(), &mini), "accept up to 32 ids per mod");
    CHECK(!ad.canvas_set(1, "extra", &mini) && ad.canvas_set(1, "0", &moved) && ad.canvas_set(2, "extra", &mini),
          "at the v35 id limit allow replacement and other mods");
    std::vector<EmfCanvasCmd> long_list(2049);
    long_list[2047] = step;
    long_list[2048] = m2;
    CHECK(ad.canvas_draw(1, "0", long_list.data(), 2049) && ad.canvases[K(1, "0")].a[0] == 3100,
          "v35 ignores commands after the first 2048");
    ad.world_ended();
    CHECK(ad.canvases.empty() && cnv::info(0).canvases == 0, "EMF ends all snapshots before the next client world");

    // the plugin's owner retires (EMF unloaded): Kiln ends every canvas itself
    CHECK(ad.canvas_set(3, "m", &mini) && ad.canvas_draw(3, "m", &step, 1) && cnv::info(0).canvases == 1, "one more");
    map_owner_retired(ad.plugin);
    CHECK(cnv::info(0).canvases == 0, "the EMF plugin retired: Kiln ends its canvases");
}

void no_backend() {
    cnv::reset();
    // Exercise the existing v35 slots via a fixture table. The shipping plugin still returns unsupported.
    static Adapter fixture;
    fixture = {};
    EmfApi api{};
    api.version = 35;
    api.size = offsetof(EmfApi, canvas_draw) + sizeof api.canvas_draw;
    api.canvas_set = [](const char* id, const EmfCanvas* c) { return fixture.canvas_set(1, id, c); };
    api.canvas_draw = [](const char* id, const EmfCanvasCmd* cmds, uint32_t n) {
        return fixture.canvas_draw(1, id, cmds, n);
    };
    const EmfCanvas panel = canvas(0, 0, 100, 100);
    EmfCanvasCmd cmd = map_cmd(100, 100, 4);
    CHECK(api.canvas_set("fixture", &panel) && !api.canvas_draw("fixture", &cmd, 1), "no producer through v35 slots");
    fixture.map = map_table();
    CHECK(api.canvas_draw("fixture", &cmd, 1) && cnv::info(0).canvases == 1 && api.canvas_set("fixture", nullptr),
          "the v35 test slots create and remove a Kiln canvas");
    cnv::reset();
    // kiln.map without v5 (an older core): the adapter's MAP is unsupported, nothing of Kiln is called
    KilnMapApi v4 = *map_table();
    v4.header.size = KILN_MAP_V4_SIZE;
    Adapter ad;
    ad.map = &v4;
    const EmfCanvas mini = canvas(20, 20, 260, 260);
    EmfCanvasCmd m = map_cmd(3000, 4000, 4);
    CHECK(ad.canvas_set(1, "mini", &mini) && !ad.canvas_draw(1, "mini", &m, 1) && cnv::info(0).canvases == 0,
          "kiln.map v4 only: canvas_draw with MAP answers false, no Kiln canvas");
    v4 = *map_table();
    v4.canvas_info = nullptr;
    CHECK(!ad.canvas_draw(1, "mini", &m, 1) && cnv::info(0).canvases == 0, "a partial v5 tail cannot run the producer");
    v4 = *map_table();
    v4.header.version = 3;
    CHECK(!ad.canvas_draw(1, "mini", &m, 1), "size alone does not qualify an older ABI");
    v4 = *map_table();
    v4.canvas_create = [](KilnOwner, const KilnMapCanvasDesc*, KilnHandle*) -> KilnResult { return KILN_OK; };
    CHECK(!ad.canvas_draw(1, "mini", &m, 1) && !ad.canvases.at(K(1, "mini")).has_map,
          "a zero handle cannot publish a MAP snapshot");
    v4 = *map_table();
    CHECK(ad.canvas_draw(1, "mini", &m, 1), "make a canvas before testing a failed removal");
    v4.canvas_destroy = [](KilnHandle) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    CHECK(!ad.canvas_draw(1, "mini", nullptr, 0) && ad.canvases.at(K(1, "mini")).has_map &&
              !ad.canvas_set(1, "mini", nullptr) && cnv::info().canvases == 1,
          "failed removal preserves the last snapshot and reports refusal");
    v4 = *map_table();
    ad.world_ended();
    CHECK(!cnv::info().canvases, "the same handle can be retired after the table recovers");
    // v5 there, map.canvas off on this build
    cnv::reset();
    fake::rows.erase("map.canvas");
    Adapter off;
    off.map = map_table();
    CHECK(off.canvas_set(1, "mini", &mini) && !off.canvas_draw(1, "mini", &m, 1),
          "map.canvas off: canvas_draw with MAP answers false");
    EmfCanvasCmd rect{};
    rect.kind = EMF_CANVAS_RECT_CMD;
    CHECK(off.canvas_draw(1, "mini", &rect, 1), "a list without MAP never needs Kiln: true");
}

void run() {
    contract();
    no_backend();
    cnv::reset();
}
}  // namespace emfc
