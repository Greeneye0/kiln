// SPDX-License-Identifier: MIT
// Host test of kiln-emf's canvases on Kiln (src/canvas_host.cpp over src/canvas_model.cpp) against a fake kiln.map v5: the
// calling mod's canvases, kiln.emf.canvas v1 (generation, snapshot and its buffer negotiation, map_ready) and the kiln.map
// canvases that draw the MAP command. No game.
#include "canvas_host.h"
#include "canvas_service.h"
#include "services/kiln_map.h"

#include <cmath>
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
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
    uint32_t state = KILN_MAP_CANVAS_WAITING;
    float ui_w = 0, ui_h = 0;
};
static KilnMapApi map_api{};
static std::map<KilnHandle, FakeCanvas> fake;
static KilnHandle next_handle = 100;
static bool map_present = true;
static KilnResult create_result = KILN_OK, update_result = KILN_OK;
static int creates = 0, updates = 0, destroys = 0;

static const void* KILN_CALL service(KilnStr name, uint32_t) {
    return sv(name) == KILN_MAP_SERVICE && map_present ? &map_api : nullptr;
}
static KilnResult KILN_CALL canvas_create(KilnOwner owner, const KilnMapCanvasDesc* d, KilnHandle* out) {
    if (create_result != KILN_OK) return create_result;
    ++creates;
    FakeCanvas c;
    c.desc = *d;
    c.name = std::string(sv(d->display_name));
    c.owner = owner;
    fake[*out = next_handle++] = c;
    return KILN_OK;
}
static KilnResult KILN_CALL canvas_update(KilnHandle h, const KilnMapCanvasDesc* d) {
    if (update_result != KILN_OK) return update_result;
    auto it = fake.find(h);
    if (it == fake.end()) return KILN_ERR_NOT_FOUND;
    ++updates;
    it->second.desc = *d;
    it->second.name = std::string(sv(d->display_name));
    return KILN_OK;
}
static KilnResult KILN_CALL canvas_destroy(KilnHandle h) {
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
        r.canvas_width = it->second.ui_w;
        r.canvas_height = it->second.ui_h;
    }
    *out = r;
    return KILN_OK;
}

static Mod mod_a, mod_b;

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

static void reset() {
    canvas_shutdown();
    canvas_store().clear();
    fake.clear();
    creates = updates = destroys = 0;
    create_result = update_result = KILN_OK;
    map_present = true;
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
    CHECK(s.rc == KILN_OK && s.generation == api->generation() && s.heads.size() == 2u && s.items.size() == 4u);
    CHECK(s.heads[0].corner == EMF_CANVAS_BOTTOM_RIGHT && s.heads[0].shape == EMF_CANVAS_CIRCLE && !s.heads[0].hidden);
    CHECK(near(s.heads[0].x, 16) && near(s.heads[0].y, 32) && near(s.heads[0].w, 200) && near(s.heads[0].h, 100));
    CHECK(s.heads[0].flags == KILN_EMF_CANVAS_HAS_MAP);  // no fog, no markers: no refresh
    CHECK(s.heads[0].first_item == 0 && s.heads[0].item_count == 3u && s.heads[0].after_map == 1u);  // the first rect is under the map
    CHECK(s.heads[1].hidden == 1 && s.heads[1].first_item == 3u && s.heads[1].item_count == 1u && s.heads[1].flags == 0 && s.heads[1].after_map == 0);
    CHECK(s.items[0].kind == KILN_EMF_ITEM_RECT_FILL && s.items[0].a[2] == 200 && s.items[0].rgba == 0xffffffffu);
    CHECK(s.items[1].kind == KILN_EMF_ITEM_TEXT && s.items[1].text_length == 3u && s.text.substr(s.items[1].text_offset, 3) == "N\xc3\xa5");
    CHECK(s.items[3].kind == KILN_EMF_ITEM_RECT_FILL && s.items[3].a[0] == 1);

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
    CHECK(canvas_service()->map_ready() == 0);  // not drawn yet
    // the player walks: the centre moves, the same canvas is updated
    list[1] = map_cmd(1510, 4750, 2);
    CHECK(canvas_api_draw(&mod_a, "map", list, 2));
    canvas_client_step();
    CHECK(creates == 1 && updates == 1 && near(fake.begin()->second.desc.world.min_x, 1290));
    // the game draws it and says its UI canvas is bigger than assumed: laid out again
    fake.begin()->second.state = KILN_MAP_CANVAS_DRAWN;
    fake.begin()->second.ui_w = 2560;
    fake.begin()->second.ui_h = 1440;
    CHECK(canvas_service()->map_ready() == 1);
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
    CHECK(fake.empty() && destroys == 1 && canvas_service()->map_ready() == 0);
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
    CHECK(canvas_service()->map_ready() == 0);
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

int main() {
    mod_a.id = "minimap";
    mod_b.id = "other";
    map_api.header = {sizeof(KilnMapApi), 4};
    map_api.canvas_create = &canvas_create;
    map_api.canvas_update = &canvas_update;
    map_api.canvas_destroy = &canvas_destroy;
    map_api.canvas_info = &canvas_info;
    static KilnApi api{};
    api.size = sizeof api;
    api.service = &service;
    g_api = &api;
    test_api();
    test_service_snapshot();
    test_service_sources();
    test_map_canvases();
    test_map_failures();
    std::printf("canvas_host_test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
