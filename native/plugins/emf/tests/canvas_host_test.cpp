// SPDX-License-Identifier: MIT
// Host test of kiln-emf's canvases on Kiln (src/canvas_host.cpp over src/canvas_model.cpp) against a fake kiln.map v5: the
// calling mod's canvases, kiln.emf.canvas v1 (generation, snapshot and its buffer negotiation, map_ready) and the kiln.map
// canvases that draw the MAP command. No game.
#include "canvas_host.h"
#include "canvas_service.h"
#include "services/kiln_map.h"

#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <map>
#include <set>
#include <string>
#include <thread>
#include <vector>

static int checks = 0, failures = 0;
#define CHECK(x) do { ++checks; if (!(x)) { ++failures; std::printf("FAIL %d: %s\n", __LINE__, #x); } } while (0)
static bool near(double a, double b, double eps = 1e-3) { return std::fabs(a - b) <= eps; }

namespace kemf {
const KilnApi* g_api;
KilnOwner g_owner = 7;
uint32_t g_side = KILN_SIDE_CLIENT;
Services S;
static std::vector<std::string> logs, refusals;
static uint64_t clock_ms = 1000;
uint64_t now_ms() { return clock_ms; }
void logf(int, const char* fmt, ...) {
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    logs.push_back(buf);
}
void refuse(const Mod*, const char* fn, const char* why, bool) { refusals.push_back(std::string(fn) + ": " + why); }
}  // namespace kemf
using namespace kemf;

// ---- a fake kiln.map v5 ----
struct FakeCanvas {
    KilnMapCanvasDesc desc{};
    std::string name;
    KilnOwner owner = 0;
    uint32_t state = KILN_MAP_CANVAS_WAITING, why = KILN_MAP_CANVAS_WHY_NONE;
    float ui_w = 0, ui_h = 0;
};
static KilnMapApi map_api{}, whole_api{};  // what kiln.map answers now, and the whole v5 table
static std::map<KilnHandle, FakeCanvas> fake;
static KilnHandle next_handle = 100;
static bool map_present = true;
static KilnResult create_result = KILN_OK, update_result = KILN_OK, destroy_result = KILN_OK;
static int creates = 0, updates = 0, destroys = 0, asked = 0;
static bool drawn_at_once = false;  // a new canvas is on the screen at once
static std::set<KilnOwner> revoked;  // owners that are gone: their canvases are refused and swept, as kiln.map does it

static const void* KILN_CALL service(KilnStr name, uint32_t) {
    return sv(name) == KILN_MAP_SERVICE && map_present ? &map_api : nullptr;
}
static KilnResult KILN_CALL canvas_create(KilnOwner owner, const KilnMapCanvasDesc* d, KilnHandle* out) {
    ++asked;
    if (revoked.count(owner)) return KILN_ERR_REVOKED;
    if (create_result != KILN_OK) return create_result;
    ++creates;
    FakeCanvas c;
    c.desc = *d;
    c.name = std::string(sv(d->display_name));
    c.owner = owner;
    if (drawn_at_once) c.state = KILN_MAP_CANVAS_DRAWN, c.ui_w = 1920, c.ui_h = 1080;
    fake[*out = next_handle++] = c;
    return KILN_OK;
}
static KilnResult KILN_CALL canvas_update(KilnHandle h, const KilnMapCanvasDesc* d) {
    if (update_result != KILN_OK) return update_result;
    auto it = fake.find(h);
    if (it == fake.end()) return KILN_ERR_NOT_FOUND;
    if (revoked.count(it->second.owner)) return KILN_ERR_REVOKED;
    ++updates;
    it->second.desc = *d;
    it->second.name = std::string(sv(d->display_name));
    return KILN_OK;
}
static KilnResult KILN_CALL canvas_destroy(KilnHandle h) {
    if (destroy_result != KILN_OK) return destroy_result;
    ++destroys;
    return fake.erase(h) ? KILN_OK : KILN_ERR_NOT_FOUND;
}
static KilnResult KILN_CALL canvas_info(KilnHandle h, KilnMapCanvasInfo* out) {
    if (out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    KilnMapCanvasInfo r{};
    r.size = sizeof r;
    if (h == 0) {
        r.state = KILN_MAP_CANVAS_OFF;
        std::snprintf(r.reason, sizeof r.reason, "%s", "map.canvas is off in this test");
    } else {
        auto it = fake.find(h);
        if (it == fake.end()) return KILN_ERR_NOT_FOUND;
        r.state = it->second.state;
        r.why = it->second.why;
        r.canvas_width = it->second.ui_w;
        r.canvas_height = it->second.ui_h;
    }
    *out = r;
    return KILN_OK;
}

static Mod mod_a, mod_b;

// What an owner's retirement does in kiln.map: it is gone, and its canvases with it.
static void retire(KilnOwner owner) {
    revoked.insert(owner);
    std::erase_if(fake, [owner](const auto& e) { return e.second.owner == owner; });
}

// ---- helpers ----
static EmfCanvas spec(float x, float y, float w, float h, uint8_t corner = EMF_CANVAS_TOP_LEFT, uint8_t shape = EMF_CANVAS_RECT, uint8_t hidden = 0) {
    EmfCanvas c{};
    c.size = sizeof c;
    c.corner = corner;
    c.shape = shape;
    c.hidden = hidden;
    c.x = x;
    c.y = y;
    c.w = w;
    c.h = h;
    return c;
}
static EmfCanvasCmd cmd(uint8_t kind, uint32_t rgba = 0xffffffffu) {
    EmfCanvasCmd c{};
    c.kind = kind;
    c.rgba = rgba;
    return c;
}
static EmfCanvasCmd map_cmd(float x, float z, float mpu) {
    EmfCanvasCmd c = cmd(EMF_CANVAS_MAP);
    c.a[0] = x, c.a[1] = z, c.a[2] = mpu;
    return c;
}
static EmfCanvasCmd rect_cmd(float x, float y, float w, float h) {
    EmfCanvasCmd c = cmd(EMF_CANVAS_RECT_CMD);
    c.a[0] = x, c.a[1] = y, c.a[2] = w, c.a[3] = h;
    return c;
}

struct Snap {
    std::vector<KilnEmfCanvasHead> heads;
    std::vector<KilnEmfCanvasItem> items;
    std::string text;
    uint32_t generation = 0;
    KilnResult rc = KILN_OK;
};
static Snap take(const KilnEmfCanvasApi* api, uint32_t heads = 8, uint32_t items = 64, uint32_t text = 256) {
    Snap s;
    s.heads.resize(heads);
    s.items.resize(items);
    s.text.resize(text);
    KilnEmfCanvasSnapshot io{};
    io.size = sizeof io;
    io.heads = s.heads.data(), io.head_capacity = heads;
    io.items = s.items.data(), io.item_capacity = items;
    io.text = s.text.data(), io.text_capacity = text;
    s.rc = api->snapshot(&io);
    s.generation = io.generation;
    s.heads.resize(io.head_count);
    s.items.resize(io.item_count);
    s.text.resize(io.text_used);
    return s;
}

// map_ready of a canvas by its id, through the number its head has.
static uint32_t ready(const char* id) {
    const auto view = canvas_store().view();
    for (const canvas::Canvas& c : *view)
        if (c.id == id) return canvas_service()->map_ready(c.serial);
    return canvas_service()->map_ready(0);
}

static void reset() {
    canvas_shutdown();
    canvas_store().clear();
    fake.clear();
    creates = updates = destroys = asked = 0;
    create_result = update_result = destroy_result = KILN_OK;
    map_present = true;
    drawn_at_once = false;
    revoked.clear();
    mod_a.owner = mod_b.owner = 0;
    map_api = whole_api;
    g_side = KILN_SIDE_CLIENT;
    logs.clear();
    refusals.clear();
    canvas_init(CanvasSources{});
}

static void test_api() {
    reset();
    EmfCanvas c = spec(16, 16, 220, 220);
    CHECK(canvas_api_set(&mod_a, "map", &c));
    CHECK(!canvas_api_set(&mod_b, "map", &c) && refusals.size() == 1 && refusals[0].find("another mod's") != std::string::npos);
    CHECK(!canvas_api_set(&mod_b, "map", nullptr));          // not b's: nothing to remove
    CHECK(!canvas_api_set(&mod_a, "bad id", &c) && refusals.size() == 2);
    EmfCanvas wide = c;
    wide.w = 4000;
    CHECK(!canvas_api_set(&mod_a, "map", &wide) && refusals.size() == 3 && refusals[2].find("bad numbers") != std::string::npos);
    CHECK(!canvas_api_set(nullptr, "map", &c));              // no calling mod
    EmfCanvasCmd r = rect_cmd(0, 0, 10, 10);
    CHECK(canvas_api_draw(&mod_a, "map", &r, 1));
    CHECK(!canvas_api_draw(&mod_b, "map", &r, 1));           // b cannot draw on a's canvas
    CHECK(!canvas_api_draw(&mod_a, "nope", &r, 1));
    CHECK(canvas_store().view()->at(0).cmds.size() == 1u && canvas_store().view()->at(0).owner == mod_a.id);
    CHECK(canvas_api_set(&mod_a, "map", nullptr) && canvas_store().view()->empty());
    for (int i = 0; i < 32; ++i) CHECK(canvas_api_set(&mod_a, ("c" + std::to_string(i)).c_str(), &c));
    CHECK(!canvas_api_set(&mod_a, "c32", &c) && refusals.back().find("32 canvases") != std::string::npos);
}

static void test_service_snapshot() {
    reset();
    const KilnEmfCanvasApi* api = canvas_service();
    CHECK(api->header.size == sizeof(KilnEmfCanvasApi) && api->header.version == KILN_EMF_CANVAS_VERSION);
    const uint32_t g0 = api->generation();  // the store counts on from earlier cases
    Snap none = take(api);
    CHECK(none.rc == KILN_OK && none.heads.empty() && none.items.empty());
    EmfCanvas c = spec(16, 32, 200, 100, EMF_CANVAS_BOTTOM_RIGHT, EMF_CANVAS_CIRCLE);
    CHECK(canvas_api_set(&mod_a, "map", &c));
    EmfCanvas h = spec(1, 2, 30, 40, EMF_CANVAS_TOP_RIGHT, EMF_CANVAS_RECT, 1);
    CHECK(canvas_api_set(&mod_b, "hidden", &h));
    const uint32_t g1 = api->generation();
    CHECK(g1 == g0 + 2);
    EmfCanvasCmd text = cmd(EMF_CANVAS_TEXT);
    text.a[0] = 100, text.a[1] = 11, text.a[2] = 15;
    text.s = "N\xc3\xa5";
    EmfCanvasCmd list[] = {rect_cmd(0, 0, 200, 100), map_cmd(1500, 4740, 2), text, rect_cmd(5, 5, 6, 7)};
    CHECK(canvas_api_draw(&mod_a, "map", list, 4));
    CHECK(api->generation() == g1 + 1);
    EmfCanvasCmd l2[] = {rect_cmd(1, 2, 3, 4)};
    CHECK(canvas_api_draw(&mod_b, "hidden", l2, 1));
    CHECK(canvas_api_draw(&mod_b, "hidden", l2, 1) && api->generation() == g1 + 2);  // the same list again: no change

    Snap s = take(api);
    CHECK(s.rc == KILN_OK && s.generation == api->generation() && s.heads.size() == 2u && s.items.size() == 3u);
    CHECK(s.heads[0].corner == EMF_CANVAS_BOTTOM_RIGHT && s.heads[0].shape == EMF_CANVAS_CIRCLE && !s.heads[0].hidden);
    CHECK(near(s.heads[0].x, 16) && near(s.heads[0].y, 32) && near(s.heads[0].w, 200) && near(s.heads[0].h, 100));
    CHECK(s.heads[0].flags == KILN_EMF_CANVAS_HAS_MAP);  // no fog, no markers: no refresh
    CHECK(s.heads[0].first_item == 0 && s.heads[0].item_count == 3u && s.heads[0].after_map == 1u);  // the first rect is under the map
    CHECK(s.heads[1].hidden == 1 && s.heads[1].first_item == 3u && s.heads[1].item_count == 0u && s.heads[1].flags == 0 && s.heads[1].after_map == 0);
    CHECK(s.heads[0].canvas && s.heads[1].canvas && s.heads[0].canvas != s.heads[1].canvas);
    CHECK(s.items[0].kind == KILN_EMF_ITEM_RECT_FILL && s.items[0].a[2] == 200 && s.items[0].rgba == 0xffffffffu);
    CHECK(s.items[1].kind == KILN_EMF_ITEM_TEXT && s.items[1].text_length == 3u && s.text.substr(s.items[1].text_offset, 3) == "N\xc3\xa5");
    h.hidden = 0;  // shown: its drawing is there, and it is the same canvas
    CHECK(canvas_api_set(&mod_b, "hidden", &h));
    Snap shown = take(api);
    CHECK(shown.items.size() == 4u && shown.heads[1].item_count == 1u && shown.items[3].kind == KILN_EMF_ITEM_RECT_FILL && shown.items[3].a[0] == 1);
    CHECK(shown.heads[1].canvas == s.heads[1].canvas && shown.heads[0].canvas == s.heads[0].canvas);

    // a buffer that is too small: the counts say what is needed, nothing is written
    Snap small = take(api, 1, 64, 256);
    CHECK(small.rc == KILN_ERR_BUFFER_TOO_SMALL);
    KilnEmfCanvasSnapshot io{};
    io.size = sizeof io;
    CHECK(api->snapshot(&io) == KILN_ERR_BUFFER_TOO_SMALL && io.head_count == 2u && io.item_count == 4u && io.text_used == 3u);
    io.head_capacity = 2, io.item_capacity = 4, io.text_capacity = 2;  // all but the text fit
    std::vector<KilnEmfCanvasHead> hs(2);
    std::vector<KilnEmfCanvasItem> is(4);
    char tx[3];
    io.heads = hs.data(), io.items = is.data(), io.text = tx;
    CHECK(api->snapshot(&io) == KILN_ERR_BUFFER_TOO_SMALL && io.text_used == 3u);
    io.text_capacity = 3;
    CHECK(api->snapshot(&io) == KILN_OK);
    // bad arguments
    CHECK(api->snapshot(nullptr) == KILN_ERR_INVALID_ARGUMENT);
    KilnEmfCanvasSnapshot bad{};
    bad.size = 8;
    CHECK(api->snapshot(&bad) == KILN_ERR_INVALID_ARGUMENT);
    bad.size = sizeof bad;
    bad.head_capacity = 1;  // a capacity without a pointer
    CHECK(api->snapshot(&bad) == KILN_ERR_INVALID_ARGUMENT);
}

static void test_service_sources() {
    reset();
    static std::vector<canvas::MiniMarker> markers{{1010, 2000, 0, EMF_MARKER_CIRCLE}};
    static int marker_reads = 0, fog_reads = 0;
    marker_reads = fog_reads = 0;
    CanvasSources src;
    src.markers = +[](std::vector<canvas::MiniMarker>* out) { ++marker_reads; *out = markers; };
    src.fog = +[](std::function<float(double, double)>* out) {
        ++fog_reads;
        *out = [](double, double) { return 0.0f; };
        return true;
    };
    src.image = +[](uint32_t icon, KilnHandle* out) {
        *out = icon == 1 ? 0x77 : 0;
        return icon <= 2;  // 2: still on its way; 3: unknown
    };
    canvas_init(src);
    const KilnEmfCanvasApi* api = canvas_service();
    EmfCanvas a = spec(0, 0, 220, 220), b = spec(0, 0, 220, 220);
    CHECK(canvas_api_set(&mod_a, "a", &a) && canvas_api_set(&mod_a, "b", &b));
    EmfCanvasCmd mk = cmd(EMF_CANVAS_MARKERS);
    mk.a[0] = 1000, mk.a[1] = 2000, mk.a[2] = 2;
    EmfCanvasCmd img = cmd(EMF_CANVAS_IMAGE);
    img.image = 1, img.a[2] = 8, img.a[3] = 8;
    EmfCanvasCmd img2 = img;
    img2.image = 2;
    EmfCanvasCmd la[] = {mk};
    EmfCanvasCmd lb[] = {mk, img, img2};
    CHECK(canvas_api_draw(&mod_a, "a", la, 1) && canvas_api_draw(&mod_a, "b", lb, 3));
    Snap s = take(api);
    CHECK(s.rc == KILN_OK && s.heads.size() == 2u);
    CHECK(marker_reads == 1 && fog_reads == 0);  // once for both canvases; no fog command, no fog read
    CHECK(s.heads[0].flags == KILN_EMF_CANVAS_REFRESH && s.heads[1].flags == KILN_EMF_CANVAS_REFRESH);
    CHECK(s.heads[0].item_count == 2u && s.heads[1].item_count == 3u);  // a dot, and the dot and the ready picture
    CHECK(s.items[4].kind == KILN_EMF_ITEM_IMAGE && s.items[4].image == 0x77);
    EmfCanvasCmd fog = cmd(EMF_CANVAS_FOG, 0x000000ffu);
    fog.a[0] = 1000, fog.a[1] = 2000, fog.a[2] = 2;
    EmfCanvasCmd lf[] = {fog};
    CHECK(canvas_api_draw(&mod_a, "a", lf, 1));
    s = take(api, 8, 8192, 256);  // the fog has many cells
    CHECK(s.rc == KILN_OK);
    CHECK(fog_reads == 1 && s.heads[0].item_count > 1u && (s.heads[0].flags & KILN_EMF_CANVAS_REFRESH));
    // the picture that was on its way is there: no refresh for canvas b without markers
    EmfCanvasCmd li[] = {img};
    CHECK(canvas_api_draw(&mod_a, "b", li, 1));
    s = take(api);
    CHECK(s.heads[1].flags == 0);
}

static void test_map_canvases() {
    reset();
    canvas_client_step();  // nothing to do, nothing created
    CHECK(creates == 0 && fake.empty());
    EmfCanvas c = spec(16, 16, 220, 220, EMF_CANVAS_TOP_LEFT);
    CHECK(canvas_api_set(&mod_a, "map", &c));
    canvas_client_step();
    CHECK(creates == 0);  // no list yet, no MAP
    EmfCanvasCmd list[] = {rect_cmd(0, 0, 220, 220), map_cmd(1500, 4740, 2)};
    CHECK(canvas_api_draw(&mod_a, "map", list, 2));
    canvas_client_step();
    CHECK(creates == 1 && fake.size() == 1u);
    const FakeCanvas& f = fake.begin()->second;
    CHECK(f.owner == g_owner && f.name == "EMF " + mod_a.id + ":map" && f.desc.flags == 0);
    // laid out against 1920 x 1080 until a drawn canvas says otherwise; the point at the centre, 2 m per canvas unit
    CHECK(near(f.desc.clip_x, 16) && near(f.desc.clip_y, 16) && near(f.desc.clip_width, 220) && near(f.desc.clip_height, 220));
    CHECK(near(f.desc.world.min_x, 1280) && near(f.desc.world.max_x, 1720) && near(f.desc.world.min_z, 4520) && near(f.desc.world.max_z, 4960));
    canvas_client_step();
    CHECK(creates == 1 && updates == 0);  // unchanged: nothing is called
    CHECK(ready("map") == 0);  // not drawn yet
    // the player walks: the centre moves, the same canvas is updated
    list[1] = map_cmd(1510, 4750, 2);
    CHECK(canvas_api_draw(&mod_a, "map", list, 2));
    canvas_client_step();
    CHECK(creates == 1 && updates == 1 && near(fake.begin()->second.desc.world.min_x, 1290));
    // the game draws it and says its UI canvas is bigger than assumed: laid out again
    fake.begin()->second.state = KILN_MAP_CANVAS_DRAWN;
    fake.begin()->second.ui_w = 2560;
    fake.begin()->second.ui_h = 1440;
    CHECK(ready("map") == 1);
    canvas_client_step();
    CHECK(updates == 2 && near(fake.begin()->second.desc.clip_x, 16 * 4 / 3.0) && near(fake.begin()->second.desc.clip_width, 220 * 4 / 3.0));
    // the same size again: nothing more
    canvas_client_step();
    CHECK(updates == 2);
    // a corner and a wide screen: from the right edge of the UI canvas
    EmfCanvas r = spec(10, 20, 100, 100, EMF_CANVAS_TOP_RIGHT);
    CHECK(canvas_api_set(&mod_a, "map", &r));
    canvas_client_step();
    CHECK(updates == 3 && near(fake.begin()->second.desc.clip_x, 2560 - (10 + 100) * 4 / 3.0));
    // hidden: the kiln.map canvas goes; shown again: made again
    EmfCanvas hidden = r;
    hidden.hidden = 1;
    CHECK(canvas_api_set(&mod_a, "map", &hidden));
    canvas_client_step();
    CHECK(fake.empty() && destroys == 1 && ready("map") == 0);
    CHECK(canvas_api_set(&mod_a, "map", &r));
    canvas_client_step();
    CHECK(fake.size() == 1u && creates == 2);
    // no MAP any more: gone
    EmfCanvasCmd plain[] = {rect_cmd(0, 0, 1, 1)};
    CHECK(canvas_api_draw(&mod_a, "map", plain, 1));
    canvas_client_step();
    CHECK(fake.empty() && destroys == 2);
    // removed with the canvas
    CHECK(canvas_api_draw(&mod_a, "map", list, 2));
    canvas_client_step();
    CHECK(fake.size() == 1u);
    CHECK(canvas_api_set(&mod_a, "map", nullptr));
    canvas_client_step();
    CHECK(fake.empty());
    // two canvases of two mods, the last MAP of a list counts
    EmfCanvasCmd twice[] = {map_cmd(0, 0, 1), map_cmd(500, 600, 4)};
    CHECK(canvas_api_set(&mod_a, "one", &c) && canvas_api_set(&mod_b, "two", &c));
    CHECK(canvas_api_draw(&mod_a, "one", twice, 2) && canvas_api_draw(&mod_b, "two", list, 2));
    canvas_client_step();
    CHECK(fake.size() == 2u);
    bool saw_last = false;
    for (const auto& [h, fc] : fake)
        if (fc.name == "EMF " + mod_a.id + ":one") saw_last = near(fc.desc.world.min_x, 500 - 440);  // 4 m per unit: 880 m across
    CHECK(saw_last);
    // the plugin unloads: everything goes
    canvas_shutdown();
    CHECK(fake.empty() && canvas_store().view()->empty());
}

static void test_map_failures() {
    reset();
    EmfCanvas c = spec(16, 16, 220, 220);
    EmfCanvasCmd list[] = {map_cmd(0, 0, 2)};
    CHECK(canvas_api_set(&mod_a, "map", &c) && canvas_api_draw(&mod_a, "map", list, 1));
    // no kiln.map: nothing is drawn, one line, nothing breaks
    map_present = false;
    canvas_client_step();
    canvas_client_step();
    CHECK(creates == 0 && logs.size() == 1u && logs[0].find("MAP") != std::string::npos);
    CHECK(ready("map") == 0);
    // an older kiln.map table (no canvas slots)
    map_present = true;
    const uint32_t full = map_api.header.size;
    map_api.header.size = KILN_MAP_V5_SIZE - 8;
    list[0] = map_cmd(1, 1, 2);
    CHECK(canvas_api_draw(&mod_a, "map", list, 1));
    canvas_client_step();
    CHECK(creates == 0);
    map_api.header.size = full;
    // map.canvas off: the answer is UNAVAILABLE, said once with the reason, and asked again only after a change
    logs.clear();
    create_result = KILN_ERR_UNAVAILABLE;
    list[0] = map_cmd(2, 2, 2);
    CHECK(canvas_api_draw(&mod_a, "map", list, 1));
    canvas_client_step();
    canvas_client_step();
    CHECK(creates == 0 && logs.size() == 1u && logs[0].find("map.canvas is off in this test") != std::string::npos);
    create_result = KILN_OK;
    list[0] = map_cmd(3, 3, 2);
    CHECK(canvas_api_draw(&mod_a, "map", list, 1));
    canvas_client_step();
    CHECK(creates == 1);
    // an update the service answers NOT_FOUND to: made again at the next step
    fake.clear();
    update_result = KILN_ERR_NOT_FOUND;
    list[0] = map_cmd(4, 4, 2);
    CHECK(canvas_api_draw(&mod_a, "map", list, 1));
    canvas_client_step();
    update_result = KILN_OK;
    canvas_client_step();
    CHECK(creates == 2 && fake.size() == 1u);
    // a dedicated server draws nothing
    reset();
    g_side = KILN_SIDE_SERVER;
    CHECK(canvas_api_set(&mod_a, "map", &c) && canvas_api_draw(&mod_a, "map", list, 1));
    canvas_client_step();
    CHECK(creates == 0);
}

// What the game's UI frame does with the canvases: one whose rectangle is wholly outside the UI canvas is SKIPPED and tells
// no size (ui_map_canvas.cpp), the others are DRAWN and do.
static void ui_frame(float w, float h) {
    for (auto& [handle, c] : fake) {
        const bool off = c.desc.clip_x >= w || c.desc.clip_y >= h || c.desc.clip_x + c.desc.clip_width <= 0 ||
                         c.desc.clip_y + c.desc.clip_height <= 0;
        c.state = off ? KILN_MAP_CANVAS_SKIPPED : KILN_MAP_CANVAS_DRAWN;
        c.why = off ? KILN_MAP_CANVAS_WHY_OFF_SCREEN : KILN_MAP_CANVAS_WHY_NONE;
        if (!off) c.ui_w = w, c.ui_h = h;
    }
}

// A list is given once. Whatever kiln.map answered then, the map comes when the canvases are there, without a new list.
static void test_map_comes_back_without_a_new_list() {
    struct Gone {
        const char* what;
        void (*take)();
    };
    const Gone gone[] = {
        {"no kiln.map", [] { map_present = false; }},
        {"a table before v5", [] { map_api.header.size = KILN_MAP_V5_SIZE - 8; }},
        {"a version before 4", [] { map_api.header.version = 3; }},
        {"no create", [] { map_api.canvas_create = nullptr; }},
        {"no update", [] { map_api.canvas_update = nullptr; }},
        {"no destroy", [] { map_api.canvas_destroy = nullptr; }},
        {"no info", [] { map_api.canvas_info = nullptr; }},
    };
    EmfCanvas c = spec(16, 16, 220, 220);
    EmfCanvasCmd list[] = {map_cmd(0, 0, 2)};
    for (const Gone& g : gone) {
        reset();
        g.take();
        CHECK(canvas_api_set(&mod_a, "map", &c));
        CHECK(canvas_api_draw(&mod_a, "map", list, 1));  // taken: the list is kept, the rest of it is drawn
        for (int i = 0; i < 100; ++i) canvas_client_step();
        CHECK(creates == 0 && logs.size() == 1u);  // one line, not one a step
        const uint32_t generation = canvas_service()->generation();
        map_present = true;
        map_api = whole_api;
        canvas_client_step();
        CHECK(creates == 1 && fake.size() == 1u && near(fake.begin()->second.desc.world.min_x, -220));
        if (creates != 1) std::printf("  ... after: %s\n", g.what);
        CHECK(canvas_service()->generation() == generation);  // nothing was drawn again for it
        CHECK(logs.size() == 1u);
    }
    // it was there, goes and comes back: the canvas kiln.map still has is kept (not made a second time) and follows the list
    reset();
    CHECK(canvas_api_set(&mod_a, "map", &c) && canvas_api_draw(&mod_a, "map", list, 1));
    canvas_client_step();
    CHECK(creates == 1);
    map_present = false;
    canvas_client_step();
    list[0] = map_cmd(50, 0, 2);
    CHECK(canvas_api_draw(&mod_a, "map", list, 1));
    canvas_client_step();
    map_present = true;
    canvas_client_step();
    CHECK(creates == 1 && fake.size() == 1u && near(fake.begin()->second.desc.world.min_x, -170));
    // the canvas goes while kiln.map is away: destroyed when it is back, not left on the screen
    map_present = false;
    canvas_client_step();
    CHECK(canvas_api_set(&mod_a, "map", nullptr));
    canvas_client_step();
    map_present = true;
    canvas_client_step();
    CHECK(fake.empty());
}

// UNAVAILABLE may pass (the world session or the map view is not there yet): asked again by itself, not every step.
static void test_map_refusals() {
    reset();
    EmfCanvas c = spec(16, 16, 220, 220);
    EmfCanvasCmd list[] = {map_cmd(0, 0, 2)};
    CHECK(canvas_api_set(&mod_a, "a", &c) && canvas_api_draw(&mod_a, "a", list, 1));
    CHECK(canvas_api_set(&mod_b, "b", &c) && canvas_api_draw(&mod_b, "b", list, 1));
    create_result = KILN_ERR_UNAVAILABLE;
    for (int i = 0; i < 60; ++i, clock_ms += 16) canvas_client_step();
    CHECK(asked <= 2 && logs.size() == 1u);
    create_result = KILN_OK;
    for (int i = 0; i < 700; ++i, clock_ms += 16) canvas_client_step();  // eleven seconds
    CHECK(fake.size() == 2u && creates == 2);
    CHECK(logs.size() == 1u);

    // an update the service refuses: the terrain would stay at the old place, so the canvas goes and is made again later
    update_result = KILN_ERR_UNAVAILABLE;
    list[0] = map_cmd(500, 0, 2);
    CHECK(canvas_api_draw(&mod_a, "a", list, 1));
    canvas_client_step();
    CHECK(fake.size() == 1u && fake.begin()->second.name == "EMF " + mod_b.id + ":b");
    update_result = KILN_OK;
    for (int i = 0; i < 700; ++i, clock_ms += 16) canvas_client_step();
    CHECK(fake.size() == 2u && near(fake.rbegin()->second.desc.world.min_x, 280));

    // gone on kiln.map's side while the list stays: noticed and made again
    fake.clear();
    canvas_client_step();
    canvas_client_step();
    CHECK(fake.size() == 2u);
}

// A canvas in the right corner after the game's window became narrower: its rectangle is off the new UI canvas, so kiln.map
// skips it and never tells the new size. It is laid out again until the game draws it, and ends at the right place.
static void test_map_after_a_resize() {
    EmfCanvas c = spec(16, 16, 220, 220, EMF_CANVAS_TOP_RIGHT);
    EmfCanvasCmd list[] = {map_cmd(0, 0, 2)};
    const float sizes[][2] = {{1920, 1080}, {1440, 1080}, {1280, 720}, {1024, 768}};
    for (const auto& size : sizes) {
        reset();
        CHECK(canvas_api_set(&mod_a, "map", &c) && canvas_api_draw(&mod_a, "map", list, 1));
        auto run = [](float w, float h) {
            for (int i = 0; i < 120; ++i, clock_ms += 16) {
                canvas_client_step();
                ui_frame(w, h);
            }
        };
        run(3440, 1440);
        CHECK(near(fake.begin()->second.desc.clip_x, 3440 - 236 * 1440 / 1080.0, 0.01));
        run(size[0], size[1]);
        CHECK(fake.begin()->second.state == KILN_MAP_CANVAS_DRAWN);
        CHECK(near(fake.begin()->second.desc.clip_x, size[0] - 236 * size[1] / 1080.0, 0.01));
        CHECK(near(fake.begin()->second.desc.clip_width, 220 * size[1] / 1080.0, 0.01));
    }
    // the player walks all the while (the map moves under the rectangle at every step)
    reset();
    CHECK(canvas_api_set(&mod_a, "map", &c));
    for (int i = 0; i < 240; ++i, clock_ms += 16) {
        list[0] = map_cmd(static_cast<float>(i), 0, 2);
        CHECK(canvas_api_draw(&mod_a, "map", list, 1));
        canvas_client_step();
        ui_frame(i < 60 ? 3440 : 1440, i < 60 ? 1440 : 1080);
    }
    CHECK(near(fake.begin()->second.desc.clip_x, 1440 - 236, 0.01) && fake.begin()->second.state == KILN_MAP_CANVAS_DRAWN);
    // a canvas the mod itself put outside the screen stays there: it is not laid out again and again
    reset();
    EmfCanvas out = spec(3000, 16, 220, 220, EMF_CANVAS_TOP_LEFT);
    CHECK(canvas_api_set(&mod_a, "map", &out) && canvas_api_draw(&mod_a, "map", list, 1));
    for (int i = 0; i < 300; ++i, clock_ms += 16) {
        canvas_client_step();
        ui_frame(1920, 1080);
    }
    CHECK(updates == 0 && near(fake.begin()->second.desc.clip_x, 3000));
}

// Two mods' maps: what each list has under its map is hidden by its own map only. One canvas's trouble is not another's.
static void test_map_per_canvas() {
    reset();
    EmfCanvas c = spec(16, 16, 220, 220), d = spec(300, 16, 220, 220);
    EmfCanvasCmd list[] = {rect_cmd(0, 0, 220, 220), map_cmd(0, 0, 2)};
    CHECK(canvas_api_set(&mod_a, "a", &c) && canvas_api_draw(&mod_a, "a", list, 2));
    CHECK(canvas_api_set(&mod_b, "b", &d) && canvas_api_draw(&mod_b, "b", list, 2));
    canvas_client_step();
    CHECK(fake.size() == 2u);
    fake.begin()->second.state = KILN_MAP_CANVAS_DRAWN;  // a's; b's is not ready yet
    CHECK(ready("a") == 1 && ready("b") == 0);
    CHECK(canvas_service()->map_ready(0) == 0 && canvas_service()->map_ready(0xffffffffu) == 0);
    map_present = false;
    CHECK(ready("a") == 0);
    map_present = true;
    // an id that changes hands between two steps: b's canvas is b's, not a's under a new list
    const uint32_t old = canvas_store().view()->at(0).serial;
    CHECK(canvas_api_set(&mod_a, "a", nullptr));
    CHECK(canvas_api_set(&mod_b, "a", &c) && canvas_api_draw(&mod_b, "a", list, 2));
    CHECK(ready("a") == 0);
    canvas_client_step();
    CHECK(canvas_service()->map_ready(old) == 0 && fake.size() == 2u);
    for (const auto& [h, f] : fake) CHECK(f.name.find(mod_b.id) != std::string::npos);
    // a refused update whose canvas does not go either: its old map is not the list's, so what is under it is drawn, and the
    // other mod's canvas goes on
    for (auto& [h, f] : fake) f.state = KILN_MAP_CANVAS_DRAWN;
    update_result = KILN_ERR_INTERNAL, destroy_result = KILN_ERR_INTERNAL;
    list[1] = map_cmd(900, 0, 2);
    CHECK(canvas_api_draw(&mod_b, "a", list, 2));
    canvas_client_step();
    CHECK(ready("a") == 0 && ready("b") == 1 && fake.size() == 2u);
    update_result = destroy_result = KILN_OK;
    for (int i = 0; i < 400; ++i, clock_ms += 16) canvas_client_step();
    CHECK(fake.size() == 2u && near(fake.rbegin()->second.desc.world.min_x, 680));
    // kiln.map that forgets a canvas every time: not made again at every step
    creates = 0;
    for (int i = 0; i < 600; ++i, clock_ms += 16) {
        fake.clear();
        canvas_client_step();
    }
    CHECK(creates >= 4 && creates <= 8);  // two canvases: at once, then every five seconds
}

// The client's world stops: the map canvases go, the mods' canvases and lists stay and are drawn in the next world.
static void test_world_stop() {
    reset();
    EmfCanvas c = spec(16, 16, 220, 220);
    EmfCanvasCmd list[] = {map_cmd(0, 0, 2), rect_cmd(0, 0, 5, 5)};
    CHECK(canvas_api_set(&mod_a, "map", &c) && canvas_api_draw(&mod_a, "map", list, 2));
    canvas_client_step();
    CHECK(fake.size() == 1u);
    const uint32_t generation = canvas_service()->generation();
    canvas_world_stopping(KILN_WORLD_SERVER);  // a hosted game's server world: not this one
    CHECK(fake.size() == 1u && canvas_service()->generation() == generation);
    canvas_world_stopping(KILN_WORLD_CLIENT);
    CHECK(fake.empty() && ready("map") == 0);
    CHECK(canvas_service()->generation() != generation);  // the fog and the markers were that world's: read again now
    CHECK(canvas_store().view()->size() == 1u && canvas_store().view()->at(0).cmds.size() == 2u);
    canvas_client_step();  // the next world
    CHECK(fake.size() == 1u && creates == 2);
    // kiln.map is away while the world stops: the canvas it still has goes when it is back
    map_present = false;
    canvas_world_stopping(KILN_WORLD_CLIENT);
    CHECK(canvas_api_set(&mod_a, "map", nullptr));
    map_present = true;
    canvas_client_step();
    CHECK(fake.empty());
    // nothing to say without a canvas
    const uint32_t quiet = canvas_service()->generation();
    canvas_world_stopping(KILN_WORLD_CLIENT);
    CHECK(canvas_service()->generation() == quiet);
}

// After the shutdown nothing is made again, whatever a mod still calls.
static void test_shutdown_is_final() {
    reset();
    EmfCanvas c = spec(16, 16, 220, 220);
    EmfCanvasCmd list[] = {map_cmd(0, 0, 2)};
    CHECK(canvas_api_set(&mod_a, "map", &c) && canvas_api_draw(&mod_a, "map", list, 1));
    canvas_client_step();
    CHECK(fake.size() == 1u);
    canvas_shutdown();
    CHECK(fake.empty() && !canvas_api_set(&mod_a, "map", &c) && !canvas_api_draw(&mod_a, "map", list, 1));
    canvas_client_step();
    canvas_shutdown();  // twice is no harm
    CHECK(fake.empty() && creates == 1 && take(canvas_service()).heads.empty());
    canvas_init(CanvasSources{});
    CHECK(canvas_api_set(&mod_a, "map", &c) && canvas_api_draw(&mod_a, "map", list, 1));
    canvas_client_step();
    CHECK(fake.size() == 1u);
}

// A hidden canvas is not on the screen: its fog, markers and pictures are not worked out, and it asks for no refresh.
static void test_hidden_costs_nothing() {
    reset();
    static int marker_reads = 0, fog_reads = 0, image_reads = 0;
    marker_reads = fog_reads = image_reads = 0;
    CanvasSources src;
    src.markers = +[](std::vector<canvas::MiniMarker>*) { ++marker_reads; };
    src.fog = +[](std::function<float(double, double)>*) { ++fog_reads; return false; };
    src.image = +[](uint32_t, KilnHandle* out) { ++image_reads; *out = 0; return true; };
    canvas_init(src);
    EmfCanvas h = spec(0, 0, 220, 220, EMF_CANVAS_TOP_LEFT, EMF_CANVAS_RECT, 1);
    EmfCanvasCmd fog = cmd(EMF_CANVAS_FOG), marks = cmd(EMF_CANVAS_MARKERS), img = cmd(EMF_CANVAS_IMAGE);
    fog.a[2] = marks.a[2] = 2;
    img.image = 2, img.a[2] = img.a[3] = 8;
    EmfCanvasCmd list[] = {rect_cmd(0, 0, 5, 5), fog, marks, img};
    CHECK(canvas_api_set(&mod_a, "h", &h) && canvas_api_draw(&mod_a, "h", list, 4));
    Snap s = take(canvas_service());
    CHECK(s.rc == KILN_OK && s.heads.size() == 1u && s.heads[0].hidden == 1 && s.heads[0].item_count == 0u && s.items.empty());
    CHECK(s.heads[0].flags == 0 && marker_reads == 0 && fog_reads == 0 && image_reads == 0);
    h.hidden = 0;
    CHECK(canvas_api_set(&mod_a, "h", &h));  // shown again: the list is still there
    s = take(canvas_service());
    CHECK(s.heads[0].item_count == 1u && (s.heads[0].flags & KILN_EMF_CANVAS_REFRESH) && fog_reads == 1 && marker_reads == 1);
}

static const FakeCanvas* named(const std::string& name) {
    for (const auto& [h, f] : fake)
        if (f.name == name) return &f;
    return nullptr;
}

// Each map canvas belongs to the EMF mod's own owner, so kiln.map's draw limit counts the mods one by one.
static void test_map_owner_per_mod() {
    reset();
    mod_a.owner = 11, mod_b.owner = 12;
    EmfCanvas c = spec(16, 16, 220, 220);
    EmfCanvasCmd list[] = {map_cmd(0, 0, 2)};
    CHECK(canvas_api_set(&mod_a, "a", &c) && canvas_api_draw(&mod_a, "a", list, 1));
    CHECK(canvas_api_set(&mod_b, "b", &c) && canvas_api_draw(&mod_b, "b", list, 1));
    canvas_client_step();
    const FakeCanvas *a = named("EMF " + mod_a.id + ":a"), *b = named("EMF " + mod_b.id + ":b");
    CHECK(a && b && a->owner == 11 && b->owner == 12);
    // an id that changes hands: the new mod's owner, never the old one's
    CHECK(canvas_api_set(&mod_a, "a", nullptr) && canvas_api_set(&mod_b, "a", &c) && canvas_api_draw(&mod_b, "a", list, 1));
    canvas_client_step();
    const FakeCanvas* taken = named("EMF " + mod_b.id + ":a");
    CHECK(fake.size() == 2u && taken && taken->owner == 12);
    canvas_shutdown();
    CHECK(fake.empty());
}

// Two mods that set and draw one canvas id by turns, frame after frame: it stays the first one's. The owner follows the mod
// that has the canvas, so nothing is ended and made again, and the calls leave no line a frame.
static void test_map_owner_two_mods_one_id() {
    reset();
    mod_a.owner = 11, mod_b.owner = 12;
    EmfCanvas c = spec(16, 16, 220, 220);
    EmfCanvasCmd list[] = {map_cmd(0, 0, 2)};
    CHECK(canvas_api_set(&mod_a, "a", &c) && canvas_api_draw(&mod_a, "a", list, 1));
    canvas_client_step();
    CHECK(creates == 1 && destroys == 0);
    for (int i = 0; i < 600; ++i, clock_ms += 16) {
        list[0] = map_cmd(static_cast<float>(i), 0, 2);
        CHECK(!canvas_api_set(&mod_b, "a", &c) && !canvas_api_draw(&mod_b, "a", list, 1));
        CHECK(canvas_api_set(&mod_a, "a", &c) && canvas_api_draw(&mod_a, "a", list, 1));
        canvas_client_step();
    }
    CHECK(creates == 1 && destroys == 0 && fake.size() == 1u && fake.begin()->second.owner == 11 && logs.empty());
}

// A mod that unloads while its map shows: kiln.map sweeps the canvas and refuses the owner. The adapter takes that as the
// end of that map: nothing said, nothing asked again and again, nothing left, the other mod's map goes on.
static void test_map_owner_gone() {
    reset();
    mod_a.owner = 11, mod_b.owner = 12;
    EmfCanvas c = spec(16, 16, 220, 220);
    EmfCanvasCmd list[] = {map_cmd(0, 0, 2)};
    CHECK(canvas_api_set(&mod_a, "a", &c) && canvas_api_draw(&mod_a, "a", list, 1));
    CHECK(canvas_api_set(&mod_b, "b", &c) && canvas_api_draw(&mod_b, "b", list, 1));
    canvas_client_step();
    CHECK(fake.size() == 2u);
    retire(11);
    const int before = asked;
    for (int i = 0; i < 1500; ++i, clock_ms += 16) {  // 24 s: several of the five-second retries, were there any
        list[0] = map_cmd(static_cast<float>(i), 0, 2);
        canvas_api_draw(&mod_a, "a", list, 0);  // an empty list and the map again: no new call gets through
        canvas_api_draw(&mod_a, "a", list, 1);
        canvas_client_step();
    }
    CHECK(asked - before <= 1 && logs.empty() && fake.size() == 1u && ready("a") == 0);
    if (!logs.empty()) std::printf("  ... said: %s\n", logs.front().c_str());
    CHECK(named("EMF " + mod_b.id + ":b"));
    // hiding and removing it afterwards, and the world stopping, are quiet too
    EmfCanvas hidden = c;
    hidden.hidden = 1;
    CHECK(canvas_api_set(&mod_a, "a", &hidden));
    canvas_client_step();
    canvas_world_stopping(KILN_WORLD_CLIENT);
    canvas_client_step();
    CHECK(canvas_api_set(&mod_a, "a", nullptr));
    canvas_client_step();
    CHECK(logs.empty() && fake.size() == 1u);
    // a reloaded mod: the same id under a new owner gets its map again, with or without having removed the canvas
    retire(12);
    mod_b.owner = 13;
    CHECK(canvas_api_set(&mod_b, "b", &c));  // the same place and list as before
    canvas_client_step();
    const FakeCanvas* again = named("EMF " + mod_b.id + ":b");
    CHECK(fake.size() == 1u && again && again->owner == 13 && logs.empty());
    // or only draws again, the list it had
    retire(13);
    mod_b.owner = 16;
    EmfCanvasCmd still[] = {map_cmd(0, 0, 2)};
    CHECK(canvas_api_draw(&mod_b, "b", still, 1));
    canvas_client_step();
    const FakeCanvas* redrawn = named("EMF " + mod_b.id + ":b");
    CHECK(fake.size() == 1u && redrawn && redrawn->owner == 16 && logs.empty());

    // kiln.map refuses an update because the owner is going, its canvas not swept yet: the canvas goes, nothing is said
    revoked.insert(16);
    list[0] = map_cmd(700, 0, 2);
    CHECK(canvas_api_draw(&mod_b, "b", list, 1));
    const int asked_then = asked;
    for (int i = 0; i < 700; ++i, clock_ms += 16) canvas_client_step();
    CHECK(fake.empty() && logs.empty() && asked == asked_then && ready("b") == 0);

    // an old owner's canvas that kiln.map still has when the new one takes over is ended, not left on the screen
    mod_b.owner = 14;
    CHECK(canvas_api_set(&mod_b, "b", &c));
    canvas_client_step();
    mod_b.owner = 15;
    CHECK(canvas_api_set(&mod_b, "b", &c));
    canvas_client_step();
    CHECK(fake.size() == 1u && fake.begin()->second.owner == 15);

    // the plugin starts again: nothing of the gone owners is remembered
    canvas_shutdown();
    CHECK(fake.empty());
    canvas_init(CanvasSources{});
    mod_a.owner = 11;
    revoked.clear();
    CHECK(canvas_api_set(&mod_a, "a", &c) && canvas_api_draw(&mod_a, "a", list, 1));
    canvas_client_step();
    CHECK(fake.size() == 1u && fake.begin()->second.owner == 11);
}

// Everything that may run beside everything else (under TSan too): two mods' threads set, draw and remove, the client's world
// steps and stops, Kiln.Ui takes its copies and asks for the maps, and the plugin goes in the middle of it. A copy is always
// one whole list of one mod, and no map is left or made after the end.
static void test_threads() {
    reset();
    drawn_at_once = true;
    std::atomic<bool> stop{false};
    std::atomic<int> torn{0}, copies{0}, maps_seen{0}, drawn_lists{0}, stepped{0};
    const auto mod = [&](Mod* m, const char* id, uint32_t colour) {
        EmfCanvas c = spec(16, 16, 220, 220);
        for (uint32_t n = 0; !stop.load(); ++n) {
            const uint32_t count = 1 + n % 7;  // n is in every item: a list is recognised by it
            std::vector<EmfCanvasCmd> list(count + 1, rect_cmd(0, 0, static_cast<float>(count), 5));
            for (EmfCanvasCmd& x : list) x.rgba = colour | (n & 0xffffu);
            list[0] = map_cmd(static_cast<float>(n % 50), 0, 2);
            c.x = static_cast<float>(16 + n % 3);
            canvas_api_set(m, id, &c);
            drawn_lists += canvas_api_draw(m, id, list.data(), count + 1);
            if (n % 31 == 30) canvas_api_set(m, id, nullptr);
        }
    };
    std::vector<std::thread> all;
    all.emplace_back(mod, &mod_a, "a", 0x01000000u);
    all.emplace_back(mod, &mod_b, "b", 0x02000000u);
    all.emplace_back([&] {
        for (int n = 1; !stop.load(); ++n, ++stepped) {
            clock_ms += 16;
            canvas_client_step();
            if (n % 97 == 0) canvas_world_stopping(KILN_WORLD_CLIENT);
        }
    });
    all.emplace_back([&] {
        while (!stop.load()) {
            (void)canvas_service()->generation();
            const Snap s = take(canvas_service());
            if (s.rc != KILN_OK) ++torn;
            for (const KilnEmfCanvasHead& h : s.heads) {
                for (uint32_t i = 0; i < h.item_count; ++i) {
                    const KilnEmfCanvasItem& item = s.items[h.first_item + i];
                    if (item.rgba != s.items[h.first_item].rgba || near(item.a[2], h.item_count) == false) ++torn;
                }
                maps_seen += static_cast<int>(canvas_service()->map_ready(h.canvas));
            }
            ++copies;
        }
    });
    const auto until = std::chrono::steady_clock::now() + std::chrono::seconds(60);
    while ((copies.load() < 400 || stepped.load() < 400 || drawn_lists.load() < 400 || !maps_seen.load()) &&
           std::chrono::steady_clock::now() < until)
        std::this_thread::yield();
    canvas_shutdown();
    stop.store(true);
    for (std::thread& t : all) t.join();
    CHECK(torn.load() == 0);
    CHECK(copies.load() >= 400 && stepped.load() >= 400 && drawn_lists.load() >= 400 && maps_seen.load() > 0);
    CHECK(fake.empty());
    canvas_client_step();
    CHECK(fake.empty());
}

int main() {
    mod_a.id = "minimap";
    mod_b.id = "other";
    map_api.header = {sizeof(KilnMapApi), 4};
    map_api.canvas_create = &canvas_create;
    map_api.canvas_update = &canvas_update;
    map_api.canvas_destroy = &canvas_destroy;
    map_api.canvas_info = &canvas_info;
    whole_api = map_api;
    static KilnApi api{};
    api.size = sizeof api;
    api.service = &service;
    g_api = &api;
    test_api();
    test_service_snapshot();
    test_service_sources();
    test_map_canvases();
    test_map_failures();
    test_map_comes_back_without_a_new_list();
    test_map_refusals();
    test_map_after_a_resize();
    test_map_per_canvas();
    test_world_stop();
    test_map_owner_per_mod();
    test_map_owner_two_mods_one_id();
    test_map_owner_gone();
    test_shutdown_is_final();
    test_hidden_costs_nothing();
    test_threads();
    std::printf("canvas_host_test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
