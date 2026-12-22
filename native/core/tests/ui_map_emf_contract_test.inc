// SPDX-License-Identifier: MIT
// The EMF canvas contract (dev.33 lane atlas, ask P; docs/kiln/services/map-views-and-pan.md "EMF canvases") over kiln.map's
// real producer, included by ui_map_test.cpp after ui_map_canvas_test.inc (its fake game UI). The adapter is the one that
// ships: kiln-emf's canvas_host.cpp on canvas_model.cpp, through ui_map_emf_adapter.h (test-ui-map.sh builds it). Until it
// existed a test double stood here, and the double answered false for a MAP that could not be drawn. EMF v35 does not: a
// valid drawing on a canvas the mod has is taken (true) whether or not the game shows the map now, and only a bad request is
// refused. So: true = kept, not "on the screen". What this fixture holds both sides to:
//   - one kiln.map canvas per canvas that is not hidden and whose drawing has a usable MAP command (the last one), owned by
//     the EMF mod's own KilnOwner (since 1.0; kiln-emf's for a mod that has none), so the draw limit counts EMF mods one
//     by one; ids are global, as in EMF: another mod's is refused; 32 canvases in all
//   - EmfCanvas x, y, w, h (units of a 1080-high screen, from `corner`) -> UI units: k = UI canvas height / 1080, the
//     screen EMF_W = UI canvas width / k wide; TOP_RIGHT x0 = EMF_W - x - w, BOTTOM_* y0 = 1080 - y - h
//   - MAP a[0..1] world x, z at the canvas centre, a[2] metres per canvas unit -> world bounds centre +- (w, h) * a[2] / 2:
//     the bounds have the canvas's own aspect, so Kiln's contain scale fills it exactly (units_per_metre = k / a[2])
//   - shape CIRCLE: Kiln's producer clips to the rectangle only (EMF's own rule: the game's map is not cut to a circle)
//   - no kiln.map v5, map.canvas off, a refusal or a forgotten handle: the drawing stays, and the map comes by itself
// The overlay's own rules (shapes, fog, markers, the round clip) are canvas_test.cpp's and EmfCanvasesTests.cs's.
#include "ui_map_emf_adapter.h"

namespace emfc {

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

// The producer's canvas of that name ("EMF <mod>:<id>"), 0 without one.
KilnHandle handle(const std::string& name) {
    for (const auto& c : canvases().list)
        if (c.name == name) return c.handle;
    return 0;
}
KilnMapCanvasInfo info(const std::string& name) {
    const KilnHandle h = handle(name);
    return h ? cnv::info(h) : KilnMapCanvasInfo{};
}
uint32_t live() { return cnv::info(0).canvases; }
// A client step, then the UI frame that draws what it left.
void frame(FakeGame& g, uint64_t ms = 16) {
    emfadapter::step(ms);
    cnv::frame(g);
}
void ui_size(FakeGame& g, float w, float h) {
    FakeGame::put(g.sys, 0x54, w);
    FakeGame::put(g.sys, 0x58, h);
}
bool logged(const char* what) {
    const auto& log = emfadapter::log();
    return std::any_of(log.begin(), log.end(), [&](const std::string& l) { return l.find(what) != std::string::npos; });
}

void contract() {
    cnv::reset();
    FakeGame g;
    emfadapter::start(map_table());
    // mod 1's minimap: 260 x 260 units, 20 from the top-right corner, 4 m a unit round (3000, 4000)
    const EmfCanvas mini = canvas(20, 20, 260, 260, EMF_CANVAS_TOP_RIGHT);
    CHECK(emfadapter::set(1, "mini", &mini), "EMF canvas_set: a canvas");
    emfadapter::step();
    CHECK(live() == 0, "no MAP command yet: no Kiln canvas");
    EmfCanvasCmd cmds[2] = {map_cmd(3000, 4000, 4), {}};
    cmds[1].kind = EMF_CANVAS_RECT_CMD;  // an overlay command: EMF's own, not Kiln's
    cmds[1].a[2] = cmds[1].a[3] = 10;
    CHECK(emfadapter::draw(1, "mini", cmds, 2) && live() == 0 && !emfadapter::map_ready("mini"),
          "canvas_draw with MAP: taken; nothing of Kiln is called on the mod's thread");
    fake::tick();
    frame(g);
    const KilnHandle before = handle("EMF mod1:mini");
    KilnMapCanvasInfo i = info("EMF mod1:mini");
    CHECK(before && live() == 1 && i.state == KILN_MAP_CANVAS_DRAWN && emfadapter::map_ready("mini"),
          "the Kiln canvas is made by the client step and draws");
    CHECK(canvases().list[0].owner == emfadapter::kModOwner + 1, "it belongs to the EMF mod's own owner");
    CHECK(cnv::near(i.clip_x, 1920 - 20 - 260) && cnv::near(i.clip_y, 20) && cnv::near(i.clip_width, 260),
          "TOP_RIGHT: x measured from the right edge (UI canvas 1920 x 1080: k = 1)");
    CHECK(cnv::near(i.units_per_metre, 0.25) && cnv::near(i.visible.min_x, 3000 - 520) &&
              cnv::near(i.visible.max_x, 3000 + 520) && cnv::near(i.visible.min_z, 4000 - 520) &&
              cnv::near(i.visible.max_z, 4000 + 520),
          "MAP's centre and metres a unit: the bounds have the canvas's aspect, drawn exactly (0.25 units a metre)");
    CHECK(cnv::drawn.size() == 1 && cnv::near(cnv::drawn[0].zoom, 0.25) &&
              cnv::near(cnv::drawn[0].rect[0], (1640 + 130) - 3000 * 0.25, 1e-2),
          "the game's map drawn at that scale, (3000, 4000) at the canvas's middle");

    // ids are global, as EMF's: another mod cannot change, draw or remove this one; its own canvas is its own
    const EmfCanvas other = canvas(10, 10, 100, 100, EMF_CANVAS_BOTTOM_LEFT);
    EmfCanvasCmd m2 = map_cmd(100, 100, 10);
    CHECK(!emfadapter::set(2, "mini", &other) && !emfadapter::draw(2, "mini", &m2, 1) && !emfadapter::set(2, "mini", nullptr),
          "mod 2: the same id is refused");
    CHECK(emfadapter::set(2, "other", &other) && emfadapter::draw(2, "other", &m2, 1), "mod 2: an id of its own");
    frame(g);
    KilnMapCanvasInfo i2 = info("EMF mod2:other");
    CHECK(live() == 2 && cnv::near(i2.clip_x, 10) && cnv::near(i2.clip_y, 1080 - 10 - 100) &&
              info("EMF mod1:mini").clip_x == i.clip_x && handle("EMF mod1:mini") == before,
          "BOTTOM_LEFT: y from the bottom; mod 1's canvas unchanged");

    // replace: set again moves it (the same Kiln canvas); a new MAP centre (the player moved) changes the world
    const EmfCanvas moved = canvas(40, 20, 260, 260, EMF_CANVAS_TOP_RIGHT);
    EmfCanvasCmd step = map_cmd(3100, 4000, 4);
    CHECK(emfadapter::set(1, "mini", &moved) && emfadapter::draw(1, "mini", &step, 1), "replace");
    frame(g);
    i = info("EMF mod1:mini");
    CHECK(handle("EMF mod1:mini") == before && cnv::near(i.clip_x, 1920 - 40 - 260) && cnv::near(i.visible.min_x, 3100 - 520),
          "the same Kiln canvas moved and re-centred next frame");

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
    CHECK(emfadapter::draw(1, "mini", mixed, 5), "replace the drawing with interleaved overlay and MAP commands");
    label[0] = '?';
    mixed[2].image = 0;
    frame(g);
    std::vector<emfadapter::Item> items = emfadapter::items("mini");
    CHECK(items.size() == 2 && items[0].text == "Caf\xc3\xa9" && items[1].image == 73 &&
              cnv::near(info("EMF mod1:mini").visible.min_x, 3100 - 520),
          "the overlays keep their order, UTF-8 and image id, bad coordinates are left out, the last MAP counts");
    EmfCanvasCmd sequence[] = {map_cmd(100, 100, 10), step, map_cmd(NAN, 0, 4)};
    CHECK(emfadapter::draw(1, "mini", sequence, 3) && emfadapter::items("mini").empty(), "a list replaces the last one");
    sequence[1].a[0] = 0;
    frame(g);
    CHECK(cnv::near(info("EMF mod1:mini").visible.min_x, 3100 - 520), "the last usable MAP wins; the list is the adapter's copy");

    // refused requests change nothing
    const EmfCanvas tiny = canvas(0, 0, 4, 260), nanc = canvas(NAN, 0, 100, 100), outside = canvas(1e9f, 0, 260, 260);
    CHECK(!emfadapter::set(1, "mini", &tiny) && !emfadapter::set(1, "mini", &nanc) && !emfadapter::set(1, "mini", &outside) &&
              !emfadapter::set(1, "bad id", &mini) &&
              !emfadapter::set(1, "", &mini) && !emfadapter::draw(1, "nope", &step, 1) && !emfadapter::set(1, "nope", nullptr),
          "bad numbers, a bad id or an unknown canvas: false");
    frame(g);
    CHECK(info("EMF mod1:mini").clip_width == 260 && handle("EMF mod1:mini") == before, "and the canvas as it was");

    // a place no world has is a bad number: its MAP is left out, the old place is not shown, and a good one is drawn at once
    EmfCanvasCmd huge = map_cmd(1e9f, 4000, 4);
    CHECK(emfadapter::draw(1, "mini", &huge, 1), "a MAP out of range");
    frame(g);
    CHECK(!handle("EMF mod1:mini") && !emfadapter::map_ready("mini") && info("EMF mod2:other").state == KILN_MAP_CANVAS_DRAWN,
          "no map, and mod 2's goes on");
    CHECK(emfadapter::draw(1, "mini", &step, 1), "back in range");
    frame(g);
    i = info("EMF mod1:mini");
    CHECK(i.state == KILN_MAP_CANVAS_DRAWN && cnv::near(i.visible.min_x, 3100 - 520), "drawn at the next step");
    // the farthest numbers EMF takes are within kiln.map's
    EmfCanvasCmd far_out = map_cmd(1e6f, -1e6f, 1000);
    const EmfCanvas vast = canvas(4096.0f, 4096.0f, 1080, 1080, EMF_CANVAS_BOTTOM_RIGHT);
    CHECK(emfadapter::set(1, "far", &vast) && emfadapter::draw(1, "far", &far_out, 1), "the largest place and scale");
    frame(g);
    CHECK(info("EMF mod1:far").state == KILN_MAP_CANVAS_SKIPPED && emfadapter::log().empty(),
          "kiln.map takes it (it is off the screen)");
    CHECK(emfadapter::set(1, "far", nullptr), "done");

    // hidden: not drawn; shown again: the drawing is still there
    const EmfCanvas hid = canvas(40, 20, 260, 260, EMF_CANVAS_TOP_RIGHT, 1);
    CHECK(emfadapter::set(1, "mini", &hid), "hidden");
    cnv::drawn.clear();
    frame(g);
    CHECK(cnv::drawn.size() == 1 && !emfadapter::map_ready("mini") && emfadapter::map_ready("other"),
          "EmfCanvas.hidden: its map is not drawn, the others are");
    CHECK(emfadapter::set(1, "mini", &moved), "shown again");
    frame(g);
    CHECK(info("EMF mod1:mini").state == KILN_MAP_CANVAS_DRAWN, "with no new drawing");

    // the UI canvas's size comes from a canvas that is drawn: wider, then smaller than where the panel was
    ui_size(g, 3440, 1440);
    for (int n = 0; n < 3; ++n) frame(g);
    i = info("EMF mod1:mini");
    CHECK(i.state == KILN_MAP_CANVAS_DRAWN && cnv::near(i.clip_x, 3440 - 300 * 1440.0 / 1080, 1e-2) &&
              cnv::near(i.clip_y, 20 * 1440.0 / 1080, 1e-2) && cnv::near(i.units_per_metre, 1440.0 / 1080 / 4),
          "ultrawide: laid out again against the real height and width");
    CHECK(emfadapter::set(2, "other", nullptr), "only the right-hand panel is left");
    ui_size(g, 1280, 720);
    for (int n = 0; n < 6; ++n) frame(g, 260);
    i = info("EMF mod1:mini");
    CHECK(i.state == KILN_MAP_CANVAS_DRAWN && cnv::near(i.clip_x, 1280 - 300 * 720.0 / 1080, 1e-2),
          "smaller: a panel kiln.map calls off the screen finds its way back, with no new call");
    ui_size(g, 1920, 1080);
    for (int n = 0; n < 3; ++n) frame(g);

    // a circle: accepted, drawn as its rectangle (the producer does not claim circular clipping)
    const EmfCanvas round = canvas(40, 20, 260, 260, EMF_CANVAS_TOP_RIGHT, 0, EMF_CANVAS_CIRCLE);
    CHECK(emfadapter::set(1, "mini", &round), "a circle canvas");
    cnv::drawn.clear();
    frame(g);
    CHECK(!cnv::drawn.empty() && cnv::drawn[0].clip[2] == 260 && cnv::drawn[0].clip[3] == 260,
          "a circle's map is clipped to its rectangle (EMF's rule for the game's map: paint the corners)");

    // lists without a usable MAP; removing
    EmfCanvasCmd badmap = map_cmd(3000, 4000, -1);
    CHECK(emfadapter::draw(1, "mini", &badmap, 1), "a MAP command with bad numbers is left out of a list that is taken");
    frame(g);
    CHECK(live() == 0, "the list without a usable MAP ended Kiln's canvas");
    CHECK(emfadapter::draw(1, "mini", &step, 1), "a map again");
    frame(g);
    CHECK(live() == 1 && emfadapter::draw(1, "mini", nullptr, 1), "no list at all is an empty one, as in EMF");
    frame(g);
    CHECK(live() == 0 && emfadapter::draw(1, "mini", &step, 1), "and clears the drawing");
    frame(g);
    CHECK(live() == 1 && emfadapter::set(1, "mini", nullptr) && !emfadapter::draw(1, "mini", &step, 1), "NULL removes the canvas");
    frame(g);
    CHECK(live() == 0, "and its Kiln canvas");

    // EMF's limits: 32 canvases of all mods together, 2048 commands a list
    bool all = true;
    for (int n = 0; n < 32; ++n) all = emfadapter::set(1 + n % 2, std::to_string(n).c_str(), &mini) && all;
    CHECK(all && emfadapter::canvases() == 32, "32 canvases in all");
    CHECK(!emfadapter::set(1, "extra", &mini) && !emfadapter::set(3, "extra", &mini) && emfadapter::set(1, "0", &moved),
          "at the limit: no new one for any mod, replacing goes on");
    std::vector<EmfCanvasCmd> long_list(2049);
    long_list[2047] = step;
    long_list[2048] = m2;
    CHECK(emfadapter::draw(1, "0", long_list.data(), 2049), "a list of 2049 commands is taken");
    frame(g);
    CHECK(cnv::near(info("EMF mod1:0").visible.min_x, 3100 - 520), "without what comes after the first 2048");

    // the client's world stops: no map of it stays; the next world shows the mods' drawings with no new call
    emfadapter::world_stops();
    CHECK(live() == 0 && emfadapter::canvases() == 32 && !emfadapter::map_ready("0"), "the world stops: every Kiln canvas goes");
    ++fake::client.session;
    for (int n = 0; n < 2; ++n) frame(g);
    i = info("EMF mod1:0");
    CHECK(i.state == KILN_MAP_CANVAS_DRAWN && i.session == fake::client.session && emfadapter::map_ready("0"),
          "the next world: drawn again by itself");
    --fake::client.session;

    // Kiln forgot the canvas (a retire swept the owner): made again. The plugin unloads: nothing is left, nothing is made
    frame(g);
    map_owner_retired(emfadapter::kModOwner + 1);
    CHECK(live() == 0, "the owner's canvases swept");
    for (int n = 0; n < 2; ++n) frame(g);
    i = info("EMF mod1:0");
    CHECK(live() == 1 && emfadapter::map_ready("0"), "a stale handle is replaced by a canvas that draws (%u: %s)", i.state, i.reason);
    emfadapter::stop();
    CHECK(live() == 0 && !emfadapter::set(1, "late", &mini), "the plugin unloads: its canvases go, a late call is refused");
    frame(g);
    CHECK(live() == 0, "and nothing comes back");
}

// EMF mods count one by one at the frame's draw limit, and a mod's canvases leave with its owner.
void one_by_one() {
    cnv::reset();
    FakeGame g;
    cnv::g_ui.rect_capacity = cnv::kListRects;
    CHECK(live() == 0, "kiln.map asked once: its hooks go in at the tick");
    fake::tick();
    emfadapter::start(map_table());
    const EmfCanvas mini = canvas(20, 20, 100, 100);
    const EmfCanvasCmd m = map_cmd(3000, 4000, 4);
    for (const char* id : {"a", "b", "c"}) CHECK(emfadapter::set(1, id, &mini) && emfadapter::draw(1, id, &m, 1), "mod 1: %s", id);
    CHECK(emfadapter::set(2, "d", &mini) && emfadapter::draw(2, "d", &m, 1), "mod 2's only canvas, made last");
    cnv::g_ui.game_rects = cnv::kListRects - cnv::kForGame - 2 * cnv::kRectCost;  // room for two of the four
    for (int n = 0; n < 2; ++n) frame(g);
    CHECK(info("EMF mod1:a").state == KILN_MAP_CANVAS_DRAWN && info("EMF mod2:d").state == KILN_MAP_CANVAS_DRAWN &&
              info("EMF mod1:b").why == KILN_MAP_CANVAS_WHY_DRAW_LIMIT && info("EMF mod1:c").why == KILN_MAP_CANVAS_WHY_DRAW_LIMIT,
          "every mod's first canvas goes before any mod's second: %u %u %u %u", info("EMF mod1:a").why,
          info("EMF mod1:b").why, info("EMF mod1:c").why, info("EMF mod2:d").why);

    // mod 1's owner goes while its canvases show (kiln.map's create and update answer REVOKED from then on): they leave
    // with it, nothing is said, nothing is asked for again, mod 2's draws on
    cnv::g_ui.game_rects = 0;
    frame(g);
    const auto alive = env().owner_alive;
    env().owner_alive = [](KilnOwner o) { return o != emfadapter::kModOwner + 1; };
    map_owner_retired(emfadapter::kModOwner + 1);
    for (int n = 0; n < 40; ++n) frame(g, 500);
    CHECK(live() == 1 && handle("EMF mod2:d") && emfadapter::log().empty() && !emfadapter::map_ready("a"),
          "the unloaded mod's maps are gone and stay gone: %u canvases, %zu log lines", live(), emfadapter::log().size());
    env().owner_alive = alive;
    CHECK(emfadapter::set(1, "a", nullptr), "its EMF canvas can still be removed");
    frame(g);
    emfadapter::stop();
    CHECK(live() == 0, "the plugin unloads: nothing is left");
}

// kiln.map without canvases, or with ones that do not work now. The mod never hears of it; the map comes by itself.
void no_backend() {
    cnv::reset();
    FakeGame g;
    CHECK(live() == 0, "kiln.map asked once: its hooks go in at the tick");
    fake::tick();
    const EmfCanvas mini = canvas(20, 20, 260, 260);
    const EmfCanvasCmd m = map_cmd(3000, 4000, 4);
    EmfCanvasCmd both[2] = {m, {}};
    both[1].kind = EMF_CANVAS_RECT_CMD;
    both[1].a[2] = both[1].a[3] = 10;
    // a table that cannot be used: none, an older one, one with a hole. Nothing of it is called.
    KilnMapApi none_v4 = *map_table(), none_v3 = none_v4, hole = none_v4;
    none_v4.header.size = KILN_MAP_V4_SIZE;
    none_v3.header.version = 3;
    hole.canvas_info = nullptr;
    const std::pair<const KilnMapApi*, const char*> tables[] = {
        {nullptr, "no kiln.map"}, {&none_v4, "kiln.map v4"}, {&none_v3, "an older ABI of v5's size"}, {&hole, "a partial v5 tail"}};
    for (const auto& [table, what] : tables) {
        emfadapter::start(table);
        CHECK(emfadapter::set(1, "mini", &mini) && emfadapter::draw(1, "mini", both, 2), "%s: the drawing is taken", what);
        for (int n = 0; n < 5; ++n) frame(g);
        CHECK(live() == 0 && !emfadapter::map_ready("mini") && emfadapter::items("mini").size() == 1,
              "%s: no map, the rest of the list is there", what);
        CHECK(emfadapter::log().size() == 1, "%s: one line in the log", what);
        emfadapter::use(map_table());
        for (int n = 0; n < 2; ++n) frame(g);
        CHECK(live() == 1 && emfadapter::map_ready("mini"), "%s, then a whole kiln.map: the map comes with no new call", what);
        emfadapter::stop();
    }

    // a create that gives no handle, then one that does
    static KilnMapApi odd;
    odd = *map_table();
    odd.canvas_create = [](KilnOwner, const KilnMapCanvasDesc*, KilnHandle*) -> KilnResult { return KILN_OK; };
    emfadapter::start(&odd);
    CHECK(emfadapter::set(1, "mini", &mini) && emfadapter::draw(1, "mini", &m, 1), "a producer that gives no handle");
    for (int n = 0; n < 5; ++n) frame(g);
    CHECK(!emfadapter::map_ready("mini") && emfadapter::log().size() == 1, "is no map, and is said once");
    odd = *map_table();
    frame(g, 5000);
    CHECK(live() == 1, "asked again after five seconds");

    // a refused change: the old place is not shown meanwhile, and the new one is asked for again
    frame(g);
    const EmfCanvasCmd next = map_cmd(3400, 4000, 4);
    odd.canvas_update = [](KilnHandle, const KilnMapCanvasDesc*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    CHECK(emfadapter::map_ready("mini") && emfadapter::draw(1, "mini", &next, 1), "a new place while changing a canvas fails");
    frame(g);
    CHECK(live() == 0 && !emfadapter::map_ready("mini"), "the old map is taken away");
    odd = *map_table();
    frame(g, 5000);
    CHECK(cnv::near(info("EMF mod1:mini").visible.min_x, 3400 - 520), "the new one comes by itself");

    // a canvas that cannot be ended: it is not the list's map any more, and goes when kiln.map lets it
    frame(g);
    odd.canvas_destroy = [](KilnHandle) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    CHECK(emfadapter::map_ready("mini") && emfadapter::draw(1, "mini", nullptr, 0), "an empty list while destroying fails");
    frame(g);
    CHECK(live() == 1 && !emfadapter::map_ready("mini"), "the producer still has it, the adapter does not count on it");
    CHECK(emfadapter::set(1, "mini", nullptr) && emfadapter::canvases() == 0, "the mod's canvas goes all the same");
    odd = *map_table();
    frame(g, 5000);
    CHECK(live() == 0, "and the producer's when the table recovers");
    emfadapter::stop();

    // v5 there, map.canvas off on this build
    cnv::reset();
    fake::rows.erase("map.canvas");
    CHECK(live() == 0, "map.canvas is off");
    fake::tick();
    emfadapter::start(map_table());
    CHECK(emfadapter::set(1, "mini", &mini) && emfadapter::draw(1, "mini", both, 2), "map.canvas off: the drawing is taken");
    for (int n = 0; n < 5; ++n) frame(g);
    CHECK(live() == 0 && !emfadapter::map_ready("mini") && emfadapter::items("mini").size() == 1 &&
              emfadapter::log().size() == 1 && logged("EMF mod1:mini") && logged("map.canvas"),
          "no map; kiln.log says which canvas and why, once");
    emfadapter::stop();
}

void run() {
    contract();
    no_backend();
    one_by_one();
    cnv::reset();
}
}  // namespace emfc
