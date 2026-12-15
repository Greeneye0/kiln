// SPDX-License-Identifier: MIT
// EMF v34 map cursor/clicks and v35 fog/game-map snapshots against native service fakes. No game.
#include "canvas_host.h"
#include "emf_internal.h"
#include "services/kiln_map.h"
#include "services/kiln_markers_map.h"

#include <algorithm>
#include <cmath>
#include <cstdio>
#include <limits>
#include <set>
#include <string>
#include <thread>
#include <vector>

static int checks = 0, failures = 0;
#define CHECK(x) do { ++checks; if (!(x)) { ++failures; std::printf("FAIL %d: %s\n", __LINE__, #x); } } while (0)

namespace kemf {
const KilnApi* g_api;
KilnOwner g_owner = 1;
uint32_t g_side = KILN_SIDE_CLIENT;
Services S;
thread_local Context t_ctx;
static Mod mod;
Mod* caller_mod(const void*) { return &mod; }
static uint64_t clock_ms = 1000;
uint64_t now_ms() { return clock_ms; }
static std::set<std::string> unsupported_fns;
void unsupported(const Mod*, const char* fn, const char*) { unsupported_fns.insert(fn); }
void refuse(const Mod*, const char*, const char*, bool) {}
void note_call(const char*) {}
static bool callback_fault = false;
bool guarded(Mod*, const char*, ThunkFn fn, void* p) { if (callback_fault) return false; fn(p); return true; }
}  // namespace kemf
using namespace kemf;

static KilnMapApi map_api{};
static KilnMarkersMapApi rows_api{};
static KilnUiApi ui_api{};
static KilnClientApi client_api{};
static KilnMapView view{};
static KilnMapFog fog{};
static KilnClientState client{};
static std::vector<KilnMarkerGameRowDetail> game_rows;
static std::vector<uint8_t> fog_bytes;
static KilnUiPointerFn pointer_fn = nullptr;
static void* pointer_user = nullptr;
static bool main_thread = true, map_present = true, rows_present = true, world_present = true;
static KilnResult view_result = KILN_OK, fog_result = KILN_OK, rows_result = KILN_OK;
static int fog_reads = 0, subscriptions = 0, unsubscriptions = 0;

static const void* KILN_CALL service(KilnStr name, uint32_t) {
    if (sv(name) == KILN_MAP_SERVICE && map_present) return &map_api;
    if (sv(name) == KILN_MARKERS_MAP_SERVICE && rows_present) return &rows_api;
    return nullptr;
}
static uintptr_t KILN_CALL world(uint32_t kind) { return world_present && kind == KILN_WORLD_CLIENT ? 0x1000 : 0; }
static KilnResult KILN_CALL read_view(KilnMapView* out) { *out = view; return view_result; }
static KilnResult KILN_CALL read_fog(KilnMapFog* out) { *out = fog; return fog_result; }
static KilnResult KILN_CALL read_texels(uint32_t x, uint32_t y, uint32_t w, uint32_t h, uint8_t* out, uint32_t stride) {
    CHECK(main_thread);
    ++fog_reads;
    for (uint32_t r = 0; r < h; ++r)
        for (uint32_t c = 0; c < w; ++c)
            out[r * stride + c] = y + r < fog.height && x + c < fog.width ? fog_bytes[(y + r) * fog.width + x + c] : 0;
    return KILN_OK;
}
static KilnResult KILN_CALL read_rows(KilnMarkerGameRowDetail* out, uint32_t cap, uint32_t* n, uint64_t* step) {
    *n = static_cast<uint32_t>(game_rows.size());
    if (step) *step = 12;
    for (uint32_t i = 0; out && i < cap && i < *n; ++i) {
        CHECK(out[i].size == sizeof *out);
        out[i] = game_rows[i];
    }
    return rows_result;
}
static KilnResult KILN_CALL client_state(KilnClientState* out) { *out = client; return KILN_OK; }
static bool KILN_CALL on_client_thread() { return main_thread; }
static KilnResult KILN_CALL subscribe_pointer(KilnOwner owner, KilnUiPointerFn fn, void* user, KilnHandle* out) {
    CHECK(owner == g_owner);
    ++subscriptions;
    pointer_fn = fn;
    pointer_user = user;
    *out = 42;
    return KILN_OK;
}
static KilnResult KILN_CALL unsubscribe(KilnHandle h) {
    CHECK(h == 42);
    ++unsubscriptions;
    pointer_fn = nullptr;
    return KILN_OK;
}

static void test_cursor(const EmfApi& t) {
    double x = 7, z = 9;
    CHECK(t.map_cursor(&x, &z) && x == 24 && z == 40);
    CHECK(!t.map_cursor(nullptr, &z) && !t.map_cursor(&x, nullptr));
    view.flags = KILN_MAP_VIEW_OPEN;
    CHECK(!t.map_cursor(&x, &z) && x == 24 && z == 40);
    view.flags = KILN_MAP_VIEW_CURSOR;
    CHECK(!t.map_cursor(&x, &z));
    view.flags = KILN_MAP_VIEW_OPEN | KILN_MAP_VIEW_CURSOR;
    view_result = KILN_ERR_UNAVAILABLE;
    CHECK(!t.map_cursor(&x, &z));
    view_result = KILN_OK;
    g_side = KILN_SIDE_SERVER;
    CHECK(!t.map_cursor(&x, &z));
    g_side = KILN_SIDE_CLIENT;
    view.age_ms = 121;
    CHECK(!t.map_cursor(&x, &z));
    view.age_ms = 0;
    ++view.session;
    CHECK(!t.map_cursor(&x, &z));
    --view.session;
    view.flags |= KILN_MAP_VIEW_CLIP;
    view.clip_width = view.clip_height = 1;
    CHECK(!t.map_cursor(&x, &z));
    view.clip_width = view.clip_height = 128;
    map_present = false;
    CHECK(!t.map_cursor(&x, &z));
    map_present = true;
}

static KilnResult KILN_CALL current_cursor(double* x, double* z) { *x = 32; *z = 48; return KILN_OK; }
static void test_current_cursor(const EmfApi& t) {
    map_api.cursor = &current_cursor;
    double x = 0, z = 0;
    CHECK(t.map_cursor(&x, &z) && x == 32 && z == 48); // not the last frame's (24, 40)
    // With a native tail, a stale/unfocused rejection is final, even when the saved frame still has a cursor.
    map_api.cursor = +[](double*, double*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    CHECK(!t.map_cursor(&x, &z) && x == 32 && z == 48);
    map_api.cursor = nullptr;
}

static int clicks = 0;
static EmfMapClick last_click{};
static void click_cb(const EmfMapClick* c, void* user) {
    CHECK(user == &clicks && t_ctx.mod == &mod && !t_ctx.world_cb);
    ++clicks;
    last_click = *c;
}
static void test_clicks(const EmfApi& t) {
    CHECK(!t.on_map_click(nullptr, nullptr));
    CHECK(t.on_map_click(&click_cb, &clicks));
    CHECK(pointer_fn && subscriptions == 1);
    if (!pointer_fn) return;
    KilnUiPointerPress press{};
    press.size = sizeof press;
    press.button = 1;
    press.mods = KILN_UI_MOD_SHIFT | KILN_UI_MOD_CTRL | KILN_UI_MOD_ALT;
    press.x = 32;
    press.y = 32;
    press.client_width = 128;
    press.client_height = 128;
    view.flags = KILN_MAP_VIEW_OPEN | KILN_MAP_VIEW_CLIP | KILN_MAP_VIEW_PIXELS;
    CHECK(pointer_fn(&press, pointer_user) == KILN_UI_POINTER_PASS);
    CHECK(clicks == 1 && last_click.size == sizeof last_click && last_click.button == 0);
    CHECK(last_click.mods == (EMF_MAP_SHIFT | EMF_MAP_CTRL | EMF_MAP_ALT));
    CHECK(last_click.x == 16 && last_click.z == 48);
    press.button = 3;
    CHECK(pointer_fn(&press, pointer_user) == KILN_UI_POINTER_PASS && clicks == 2 && last_click.button == 1);
    press.x = 200;
    CHECK(pointer_fn(&press, pointer_user) == KILN_UI_POINTER_PASS && clicks == 2);
    press.x = 32;
    view.flags = 0;
    CHECK(pointer_fn(&press, pointer_user) == KILN_UI_POINTER_PASS && clicks == 2);
    view.flags = KILN_MAP_VIEW_OPEN | KILN_MAP_VIEW_CLIP | KILN_MAP_VIEW_PIXELS;
    // A scaled, offset viewport and a clipped/zoomed map use press pixels, not the game's saved cursor.
    view.viewport_x = view.viewport_y = 4;
    view.viewport_width = view.viewport_height = 56;
    view.pixels_per_unit = 2;
    view.map_x = view.map_y = -16;
    view.map_width = view.map_height = 64;
    view.clip_x = view.clip_y = 0;
    view.clip_width = view.clip_height = 28;
    press.x = press.y = 40;  // client / viewport scale 2: UI (8,8), world (24,40)
    CHECK(pointer_fn(&press, pointer_user) == KILN_UI_POINTER_PASS && clicks == 3);
    CHECK(last_click.x == 24 && last_click.z == 40);
    view.age_ms = 121;
    CHECK(pointer_fn(&press, pointer_user) == KILN_UI_POINTER_PASS && clicks == 3);
    view.age_ms = 0;
    callback_fault = true;
    CHECK(pointer_fn(&press, pointer_user) == KILN_UI_POINTER_PASS && clicks == 3);
    callback_fault = false;
    CHECK(pointer_fn(&press, pointer_user) == KILN_UI_POINTER_PASS && clicks == 3);  // fault disabled only this listener
    for (int i = 1; i < 15; ++i) CHECK(t.on_map_click(&click_cb, &clicks));
    // Upstream accepts the registration on a dedicated server; there is simply no window to signal it.
    g_side = KILN_SIDE_SERVER;
    auto* ui = S.ui; S.ui = nullptr;
    CHECK(t.on_map_click(&click_cb, &clicks));
    CHECK(!t.on_map_click(&click_cb, &clicks));
    S.ui = ui; g_side = KILN_SIDE_CLIENT;
    CHECK(!t.on_map_click(&click_cb, &clicks) && subscriptions == 1);
}

static void test_fog(const EmfApi& t) {
    float explored = 7;
    CHECK(!t.fog_at(16, 48, &explored) && explored == 7);  // request starts the lazy client-step copy
    map_client_step();
    CHECK(fog_reads == 1);
    CHECK(t.fog_at(16, 48, &explored) && std::fabs(explored - 128.0f / 255.0f) < 0.00001f);
    CHECK(t.fog_at(0, 64, &explored) && explored == 1);
    for (const double outside : {-1.0, 64.0, std::numeric_limits<double>::infinity(), std::numeric_limits<double>::quiet_NaN()})
        CHECK(t.fog_at(outside, 48, &explored) && explored == 0);
    CHECK(!t.fog_at(0, 0, nullptr));
    main_thread = false;
    std::thread reader([&] { CHECK(t.fog_at(16, 48, &explored) && explored > 0.5f); });
    reader.join();
    main_thread = true;
    clock_ms += 499;
    map_client_step();
    CHECK(fog_reads == 1);
    ++clock_ms;
    fog_bytes[5] = 255;
    map_client_step();
    CHECK(fog_reads == 2 && t.fog_at(16, 48, &explored) && explored == 1);
    // a canvas's FOG command samples the same copy of this moment (canvas_host.cpp), also after a newer copy replaced it
    std::function<float(double, double)> sampler;
    CHECK(fog_source(&sampler) && sampler(16, 48) == 1 && sampler(-1, 48) == 0 && sampler(0, 64) == 1);
    ++client.generation;
    ++client.client_session;
    explored = 8;
    CHECK(!t.fog_at(16, 48, &explored) && explored == 8);  // never sample a previous world
    CHECK(sampler(16, 48) == 1);                           // a sampler already taken keeps its copy
    std::function<float(double, double)> none;
    CHECK(!fog_source(&none) && !none);
    fog.session = client.client_session;
    clock_ms += 500;
    map_client_step();
    CHECK(t.fog_at(16, 48, &explored) && explored == 1);
    g_side = KILN_SIDE_SERVER;
    CHECK(!t.fog_at(16, 48, &explored) && !fog_source(&none));
    g_side = KILN_SIDE_CLIENT;
}

static KilnResult KILN_CALL exact_extent(KilnMapFogExtent* out) {
    *out = {sizeof *out, 0, fog.session, 50, fog.world_depth}; return KILN_OK;
}
static void test_fog_extent(const EmfApi& t) {
    map_api.fog_extent = &exact_extent;
    fog_bytes[7] = 255; // x=52 is inside the padded grid, outside the exact width=50
    clock_ms += 500;
    map_client_step();
    float value = 0;
    CHECK(t.fog_at(52, 48, &value) && value == 0);
    CHECK(t.fog_at(49, 48, &value) && value == 1);
    map_api.fog_extent = +[](KilnMapFogExtent*) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    clock_ms += 500; map_client_step(); value = 7;
    CHECK(!t.fog_at(16, 48, &value) && value == 7);
    map_api.fog_extent = &exact_extent;
    clock_ms += 500; map_client_step();
    CHECK(t.fog_at(16, 48, &value));
    map_api.fog_extent = nullptr;
}

static void test_fog_lifetime(const EmfApi& t) {
    float value = 8;
    const int before = fog_reads;
    clock_ms += 10000;
    map_client_step();
    CHECK(fog_reads == before);  // no mod has requested a sample in the last ten seconds
    CHECK(t.fog_at(16, 48, &value));  // EMF keeps its last copy while idle, too
    clock_ms += 500;
    fog_result = KILN_ERR_UNAVAILABLE;
    map_client_step();
    value = 8;
    CHECK(!t.fog_at(16, 48, &value) && value == 8);
    fog_result = KILN_OK;
    const uint32_t size = map_api.header.size;
    map_api.header.size = offsetof(KilnMapApi, fog_read);  // pre-v3 table: never read the absent member
    map_client_step();
    CHECK(fog_reads == before);
    map_api.header.size = size;
    map_client_step();
    CHECK(t.fog_at(16, 48, &value) && value == 1);
    map_world_stopping(KILN_WORLD_SERVER);  // a host's server world is not its client fog
    CHECK(t.fog_at(16, 48, &value));
    map_world_stopping(KILN_WORLD_CLIENT);
    value = 8;
    CHECK(!t.fog_at(16, 48, &value) && value == 8);
    world_present = false;
    CHECK(!t.fog_at(16, 48, &value));
    world_present = true;
}

static void test_game_markers(const EmfApi& t) {
    game_rows.resize(3);
    for (uint32_t i = 0; i < game_rows.size(); ++i) {
        auto& row = game_rows[i];
        row.size = sizeof row;
        row.entity = 400;
        row.marker.type = 100 + i;
        row.marker.visibility = i + 1;  // Hint, Visible, Completed
        row.marker.position = {double(i), 12.5, 42};
    }
    KilnMarkerGameRowDetail no_type{};
    no_type.size = sizeof no_type;
    game_rows.insert(game_rows.begin(), no_type);  // EMF skips entries without a type
    KilnMarkerGameRowDetail pin{};
    pin.size = sizeof pin;
    pin.marker.type = 999;
    game_rows.push_back(pin);  // a player pin without an entity: EMF must not enumerate it
    CHECK(t.map_markers(nullptr, 0) == 3);
    EmfGameMarker out[4];
    std::memset(out, 0x5a, sizeof out);
    CHECK(t.map_markers(out, 2) == 3);
    CHECK(out[0].size == sizeof *out && out[0].type == 100 && !out[0].flags && out[0].y == 12.5);
    CHECK(out[1].type == 101 && out[1].flags == EMF_GAME_MARKER_SHOWN && out[2].size == 0x5a5a5a5au);
    CHECK(t.map_markers(out, 4) == 3 && out[2].flags == EMF_GAME_MARKER_SHOWN);
    game_rows.resize(600, game_rows[1]);
    CHECK(t.map_markers(nullptr, 0) == 512);
    rows_result = KILN_ERR_UNAVAILABLE;
    CHECK(t.map_markers(out, 4) == 0);
    rows_result = KILN_OK;
    g_side = KILN_SIDE_SERVER;
    CHECK(t.map_markers(out, 4) == 0);
    g_side = KILN_SIDE_CLIENT;
    const uint32_t size = rows_api.header.size;
    rows_api.header.size = offsetof(KilnMarkersMapApi, game_rows_detail);
    CHECK(t.map_markers(out, 4) == 0);
    rows_api.header.size = size;
    rows_present = false;
    CHECK(t.map_markers(out, 4) == 0);
    rows_present = true;
    world_present = false;
    CHECK(t.map_markers(out, 4) == 0);
    world_present = true;
}

int main() {
    KilnApi api{};
    api.service = &service;
    api.world = &world;
    g_api = &api;
    mod.id = "map-test";
    mod.owner = 11;
    map_api.header = {sizeof map_api, KILN_MAP_VERSION};
    map_api.view = &read_view;
    map_api.fog = &read_fog;
    map_api.fog_read = &read_texels;
    rows_api.header = {sizeof rows_api, KILN_MARKERS_MAP_VERSION};
    rows_api.game_rows_detail = &read_rows;
    ui_api.header = {sizeof ui_api, KILN_UI_VERSION};
    ui_api.subscribe_pointer_press = &subscribe_pointer;
    ui_api.unsubscribe = &unsubscribe;
    S.ui = &ui_api;
    client_api.state = &client_state;
    client_api.on_client_thread = &on_client_thread;
    S.client = &client_api;
    client.size = sizeof client;
    client.generation = 1;
    client.client_session = 9;
    view.size = sizeof view;
    view.session = client.client_session;
    view.flags = KILN_MAP_VIEW_OPEN | KILN_MAP_VIEW_CURSOR;
    view.cursor_x = 24;
    view.cursor_z = 40;
    view.map_width = view.map_height = 128;
    view.clip_width = view.clip_height = 128;
    view.viewport_width = view.viewport_height = 128;
    view.world_width = view.world_depth = 64;
    view.pixels_per_unit = 1;
    fog.size = sizeof fog;
    fog.flags = KILN_MAP_FOG_READ | KILN_MAP_FOG_PRESENT;
    fog.session = client.client_session;
    fog.texel_metres = 16;
    fog.world_depth = 64;
    fog.width = fog.height = 4;
    fog_bytes.assign(16, 0);
    fog_bytes[0] = 255;
    fog_bytes[5] = 128;
    EmfApi t{};
    fill_map(&t);
    test_cursor(t);
    test_current_cursor(t);
    test_clicks(t);
    test_fog(t);
    test_fog_extent(t);
    test_fog_lifetime(t);
    test_game_markers(t);
    map_shutdown();
    CHECK(unsubscriptions == 1 && !pointer_fn);
    std::printf("map_test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
