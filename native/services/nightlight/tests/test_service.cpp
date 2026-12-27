// SPDX-License-Identifier: MIT
// The whole kiln.nightlight service (../nightlight.cpp) over a fake Kiln API: off on a build Kiln has not read, nothing hooked
// before a hold, the placement, a picture through all its links, and a fault. One scenario per process (the service keeps its
// state for the life of one): test_service <scenario>. No game.
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <set>
#include <string>
#include <thread>
#include <vector>

#include "kiln_api.h"
#include "services/kiln_hooks.h"
#include "services/kiln_camera.h"
#include "services/kiln_queries.h"
#include "services/kiln_nightlight.h"
#include "windows.h"

extern "C" KilnResult kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info);
extern "C" const char* kiln_service_manifest(void);

static std::atomic<uint64_t> g_ms{1000000};
uint64_t GetTickCount64() { return g_ms.load(); }

namespace {

int g_failed = 0;
#define CHECK(x)                                                    \
    do {                                                            \
        if (!(x)) {                                                 \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #x); \
            ++g_failed;                                             \
        }                                                           \
    } while (0)

bool near(float a, float b) { return std::fabs(a - b) <= 1e-5f * std::max(1.0f, std::fabs(b)); }

// ---- the fake Kiln ----
std::set<std::string> g_features;
std::map<std::string, int64_t> g_constants;
std::map<std::string, uintptr_t> g_symbols;
std::map<uintptr_t, KilnMidFn> g_links;  // placed, by site
std::vector<std::string> g_labels;
std::vector<std::pair<int, std::string>> g_log;
const KilnNightLightApi* g_table = nullptr;
int g_unchecked_at = -1;  // the placement (0-based, counted over calls) that finds a thread it cannot check
int g_refused_at = -1;    // the placement that fails for good
int g_places = 0;
uint32_t g_side = KILN_SIDE_CLIENT;
KilnHooksApi g_hooks{};

std::string text(KilnStr s) { return std::string(s.ptr, s.len); }

void KILN_CALL fake_log(KilnOwner, int32_t level, KilnStr line) { g_log.emplace_back(level, text(line)); }
bool KILN_CALL fake_feature(KilnStr name) { return g_features.count(text(name)) != 0; }
KilnResult KILN_CALL fake_constant(KilnStr name, int64_t* out) {
    const auto it = g_constants.find(text(name));
    if (it == g_constants.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}
KilnResult KILN_CALL fake_symbol(KilnStr name, uintptr_t* out) {
    const auto it = g_symbols.find(text(name));
    if (it == g_symbols.end()) return KILN_ERR_NOT_FOUND;
    *out = it->second;
    return KILN_OK;
}
KilnResult KILN_CALL fake_mid2_checked(KilnOwner, uintptr_t target, const KilnHookOrder* order, KilnMidFn fn, void*, KilnHandle* out,
                                       uint32_t* unchecked) {
    const int n = g_places++;
    if (n == g_unchecked_at) {
        *unchecked = 1;
        return static_cast<KilnResult>(KILN_HOOKS_ERR_UNCHECKED);
    }
    if (n == g_refused_at) return KILN_ERR_UNAVAILABLE;
    CHECK(!g_links.count(target));  // never twice
    g_links[target] = fn;
    g_labels.push_back(text(order->label));
    *out = 1;
    return KILN_OK;
}
KilnCameraApi camera{};
KilnQueriesCellsApi cells{};
int rays = 0, frames = 0;
enum class Roof { Open, Doorway, Covered };
Roof roof = Roof::Open;
bool loaded = true;
uint32_t world = 1;
KilnResult KILN_CALL visual(KilnCameraVisual* out, uint32_t* reason) {
    ++frames;
    CHECK(out->size == sizeof *out && reason);
    *reason = 0;
    out->valid = 1;
    out->local_generation = world;
    out->pose.position[0] = 44;
    out->pose.position[1] = 12;
    out->pose.position[2] = 32;
    return KILN_OK;
}
KilnResult KILN_CALL cast(KilnOwner owner, const KilnQueryCastRequest* q, KilnQueryCastResult* out) {
    CHECK(owner == 7 && q->world == KILN_WORLD_CLIENT && q->size == sizeof *q && out->size == sizeof *out);
    CHECK(q->from.x == 44 && q->from.y == 12 && q->from.z == 32 && q->to.y > q->from.y);
    CHECK(q->shape == KILN_QUERY_SHAPE_BALL && q->half.x == 0);
    out->ok = loaded;
    ++rays;
    const double dx = q->to.x - q->from.x, dz = q->to.z - q->from.z;
    CHECK(q->to.y - q->from.y == 32 && (dx == 0 || dz == 0));
    CHECK((dx == 0 && dz == 0) || std::abs(dx + dz) == 24);
    // A doorway has the middle under the eaves and the two positive directions open.
    out->hit = roof == Roof::Covered || (roof == Roof::Doorway && dx <= 0 && dz <= 0);
    return KILN_OK;
}
const void* KILN_CALL fake_service(KilnStr name, uint32_t) {
    if (text(name) == KILN_CAMERA_SERVICE && camera.get_visual) return &camera;
    if (text(name) == KILN_QUERIES_CELLS_SERVICE && cells.cast) return &cells;
    return text(name) == KILN_HOOKS_SERVICE ? &g_hooks : nullptr;
}
KilnResult KILN_CALL fake_register(KilnOwner, KilnStr name, const void* table) {
    CHECK(text(name) == KILN_NIGHTLIGHT_SERVICE);
    g_table = static_cast<const KilnNightLightApi*>(table);
    return KILN_OK;
}
uint32_t KILN_CALL fake_side() { return g_side; }

const char* const kSiteNames[5] = {"night/client.LightDone", "night/client.SkyLightDone", "night/client.EyeHistogram",
                                   "night/client.EyeDone", "night/client.FogGlowStored"};
enum { kLight, kSky, kHistogram, kEyeDone, kFog };

void full_build() {
    g_features = {"render.night_light", "qualified/render.night_light", "render.night_fog_glow", "qualified/render.night_fog_glow"};
    g_constants = {{"night/light.active", 0x0c}, {"night/light.clouds", 0x58}, {"night/light.moon", 0x40},
                   {"night/light.sun_fade", 0x70}, {"night/light.moon_fade", 0x80}, {"night/factors.sky", 0x24},
                   {"night/eye.bins", 0x60}, {"night/eye.average", 0x24}, {"night/eye.main", 0x3c}, {"night/eye.second", 0x40},
                   {"night/eye.inverse", 0x44}, {"night/eye.automatic", 0x461}, {"night/fog.glow", 0xe4}};
    for (size_t i = 0; i < 5; ++i) g_symbols[kSiteNames[i]] = 0x140001000 + 0x100 * i;
}

KilnResult load() {
    static KilnApi api{};
    api.size = sizeof api;
    api.abi_version = KILN_ABI_VERSION;
    api.log = &fake_log;
    api.feature = &fake_feature;
    api.symbol = &fake_symbol;
    api.constant = &fake_constant;
    api.service = &fake_service;
    api.register_service = &fake_register;
    api.side = &fake_side;
    g_hooks.header = {sizeof g_hooks, 2};
    g_hooks.mid2_checked = &fake_mid2_checked;
    KilnPluginInfo info{};
    info.size = sizeof info;
    return kiln_plugin_main(&api, 7, &info);
}

KilnNightLightStatus status() {
    KilnNightLightStatus s{};
    s.size = sizeof s;
    CHECK(g_table->status(&s) == KILN_OK);
    return s;
}

KilnResult set(float moon, float sky, float ambient, float fog, float limit = 0, float fade = 0) {
    const KilnNightLight v{sizeof(KilnNightLight), moon, sky, ambient, fog, limit};
    return g_table->set(&v, fade);
}

bool logged(int level, const char* part) {
    return std::any_of(g_log.begin(), g_log.end(),
                       [&](const auto& l) { return l.first == level && l.second.find(part) != std::string::npos; });
}

// ---- the fake game: the four blocks of one picture ----
struct Picture {
    uint8_t light[0x90];
    uint8_t factors[0x44];
    uint8_t eye[0x600];
    uint8_t fog[0x200];
};

void put(uint8_t* at, float v) { std::memcpy(at, &v, 4); }
float get(const uint8_t* at) {
    float v;
    std::memcpy(&v, at, 4);
    return v;
}

Picture midnight() {
    Picture p{};
    for (int i = 0; i < 3; ++i) {
        put(p.light + 0x0c + 4 * i, 0.1f * (i + 1));
        put(p.light + 0x40 + 4 * i, 0.2f * (i + 1));
        put(p.light + 0x58 + 4 * i, 0.3f * (i + 1));
        put(p.factors + 0x24 + 4 * i, 0.4f * (i + 1));
        put(p.fog + 0xe4 + 4 * i, 0.5f * (i + 1));
    }
    put(p.light + 0x70, 0);  // the sun's fade
    put(p.light + 0x80, 1);  // the moon's
    const uint32_t bins[2] = {900, 100};
    std::memcpy(p.eye + 0x60, bins, sizeof bins);
    put(p.eye + 0x24, -8.0f);
    put(p.eye + 0x3c, 6.71f);
    put(p.eye + 0x40, 3.62f);
    put(p.eye + 0x44, 1 / 6.71f);
    p.eye[0x461] = 1;
    return p;
}

void call(int site, uintptr_t address) {
    const auto it = g_links.find(g_symbols[kSiteNames[site]]);
    if (it == g_links.end()) return;
    KilnRegisters r{};
    if (site == kSky) r.rdx = address;
    else if (site == kFog) r.r14 = address;
    else r.rdi = address;
    it->second(&r, nullptr);
}

void draw(Picture& p) {
    call(kLight, reinterpret_cast<uintptr_t>(p.light));
    call(kSky, reinterpret_cast<uintptr_t>(p.factors));
    call(kHistogram, reinterpret_cast<uintptr_t>(p.eye));
    call(kEyeDone, reinterpret_cast<uintptr_t>(p.eye));
    call(kFog, reinterpret_cast<uintptr_t>(p.fog));
}

bool same(const Picture& a, const Picture& b) { return std::memcmp(&a, &b, sizeof a) == 0; }

// ---- scenarios ----
void off() {
    CHECK(std::string(kiln_service_manifest()).find("\"sides\":[\"client\"]") != std::string::npos);
    full_build();
    g_features = {"render.night_light", "render.night_fog_glow"};  // found, but not read on this build
    CHECK(load() == KILN_OK && g_table);
    const KilnNightLightStatus s = status();
    CHECK(!s.available && !s.fog_available && !s.hooked && std::strstr(s.reason, "has not read"));
    CHECK(logged(KILN_LOG_WARN, "off on this game build"));
    CHECK(set(0, 0, 0, 0) == KILN_ERR_UNAVAILABLE);
    CHECK(g_table->set(nullptr, 0) == KILN_ERR_UNAVAILABLE);
    CHECK(g_places == 0);
}

void not_found() {
    full_build();
    g_features.clear();
    CHECK(load() == KILN_OK);
    CHECK(!status().available && std::strstr(status().reason, "not found"));
    CHECK(set(0, 0, 0, 0) == KILN_ERR_UNAVAILABLE && g_places == 0);
}

void odd_offset() {
    full_build();
    g_constants["night/light.moon"] = 0x41;
    CHECK(load() == KILN_OK);
    CHECK(!status().available && set(0, 0, 0, 0) == KILN_ERR_UNAVAILABLE && g_places == 0);
}

void server() {
    full_build();
    g_side = KILN_SIDE_SERVER;
    CHECK(load() == KILN_ERR_UNAVAILABLE && !g_table);
}

void no_fog() {
    full_build();
    g_features.erase("qualified/render.night_fog_glow");
    CHECK(load() == KILN_OK);
    CHECK(status().available && !status().fog_available && std::strstr(status().reason, "fog glow"));
    CHECK(set(0, 0, 1, 0) == KILN_OK);
    CHECK(g_places == 4 && status().hooked);
    CHECK(status().moon == 0 && status().fog_glow == 1);  // what is drawn, not what was asked for
}

void placement() {
    full_build();
    CHECK(load() == KILN_OK);
    CHECK(status().available && status().fog_available && !status().hooked && !status().reason[0]);
    CHECK(status().moon == 1 && status().night == -1 && !status().eye_known);
    CHECK(g_table->set(nullptr, 0) == KILN_OK);
    CHECK(g_places == 0);  // nobody darkened, nothing hooked
    CHECK(set(-1, 1, 1, 1) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(set(1, NAN, 1, 1) == KILN_ERR_INVALID_ARGUMENT);
    const KilnNightLight short_values{4, 0, 0, 0, 0, 0};
    CHECK(g_table->set(&short_values, 0) == KILN_ERR_INVALID_ARGUMENT);
    KilnNightLightStatus small{};
    small.size = 8;
    CHECK(g_table->status(&small) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(g_places == 0);

    g_unchecked_at = 2;  // the third link finds a thread it cannot check
    CHECK(set(0.5f, 0.5f, 1, 0.5f) == KILN_OK);
    CHECK(g_links.size() == 2 && !status().hooked && status().available);
    CHECK(status().moon == 1 && status().fog_glow == 1 && status().eye_share == 0);  // nothing of it is drawn yet
    Picture p = midnight();
    const Picture untouched = p;
    draw(p);
    CHECK(same(p, untouched));  // the levers act only once all of theirs are in
    CHECK(set(0.5f, 0.5f, 1, 0.5f) == KILN_OK);
    CHECK(g_links.size() == 5 && status().hooked && g_places == 6);
    CHECK(set(0.25f, 0.5f, 1, 0.5f) == KILN_OK && g_places == 6);  // never placed twice
    CHECK(g_labels.front() == "nightlight/LightDone" && g_labels.back() == "nightlight/FogGlowStored");
}

void refused() {
    full_build();
    CHECK(load() == KILN_OK);
    g_refused_at = 1;
    CHECK(set(0, 0, 1, 0) == KILN_ERR_UNAVAILABLE);
    CHECK(!status().available && std::strstr(status().reason, "night/client.SkyLightDone"));
    CHECK(logged(KILN_LOG_ERROR, "night/client.SkyLightDone"));
    Picture p = midnight();
    const Picture untouched = p;
    draw(p);
    CHECK(same(p, untouched));
    CHECK(set(0, 0, 1, 0) == KILN_ERR_UNAVAILABLE && g_places == 2);
}

void pictures() {
    full_build();
    CHECK(load() == KILN_OK);
    const Picture untouched = midnight();

    CHECK(set(1, 1, 1, 1) == KILN_OK);  // a hold at the game's own values: hooked, reads, writes nothing
    Picture p = midnight();
    draw(p);
    CHECK(same(p, untouched));
    KilnNightLightStatus s = status();
    CHECK(s.hooked && s.drawing && s.night == 1 && s.eye_known && s.eye_brightness == -8 && s.eye_exposure == 6.71f &&
          s.eye_used == 6.71f && s.eye_share == 0);

    CHECK(set(0.25f, 0.25f, 1, 0.25f) == KILN_OK);
    p = midnight();
    draw(p);
    CHECK(near(get(p.light + 0x0c), 0.025f) && near(get(p.light + 0x40), 0.05f) && near(get(p.light + 0x58), 0.075f));
    CHECK(std::memcmp(p.factors, untouched.factors, sizeof p.factors) == 0);  // ambient 1
    CHECK(get(p.eye + 0x3c) == 3.62337f && get(p.eye + 0x40) == 3.62f && near(get(p.eye + 0x44), 1 / 3.62337f));
    CHECK(near(get(p.fog + 0xe4), 0.125f));
    uint32_t bins[2];
    std::memcpy(bins, p.eye + 0x60, sizeof bins);
    CHECK(bins[0] == 225 && bins[1] == 775);  // as much of the black as the night lost of its light
    s = status();
    CHECK(s.moon == 0.25f && s.sky == 0.25f && s.ambient == 1 && s.fog_glow == 0.25f && s.eye_share == 1 && s.eye_limit == 3.62337f);
    CHECK(s.eye_exposure == 6.71f && s.eye_used == 3.62337f && near(s.eye_black, 0.9f));
    CHECK(s.reserved[0] == 3);  // camera and cells tables absent

    CHECK(set(1, 1, 0.5f, 1, 1.25f) == KILN_OK);  // ambient alone, with a limit of its own
    p = midnight();
    draw(p);
    CHECK(near(get(p.factors + 0x24), 0.2f) && get(p.eye + 0x3c) == 1.25f);
    CHECK(std::memcmp(p.light, untouched.light, sizeof p.light) == 0 && std::memcmp(p.fog, untouched.fog, sizeof p.fog) == 0);

    CHECK(g_table->set(nullptr, 0) == KILN_OK);  // released: the game's night, byte for byte
    p = midnight();
    draw(p);
    CHECK(same(p, untouched));

    CHECK(set(0, 0, 1, 0, 0, 3600) == KILN_OK);  // a fade: nothing jumps
    s = status();
    CHECK(s.moon > 0.99f && s.moon <= 1);

    // a menu: no picture of the world for a while, so the fog keeps its glow and nothing says it is drawing
    CHECK(set(0, 0, 1, 0) == KILN_OK);
    p = midnight();
    draw(p);
    g_ms += 501;
    Picture menu = midnight();
    call(kFog, reinterpret_cast<uintptr_t>(menu.fog));
    CHECK(same(menu, untouched) && status().drawing);
    g_ms += 1000;
    CHECK(!status().drawing);

    // by day nothing changes
    Picture day = midnight();
    put(day.light + 0x70, 1);
    put(day.light + 0x80, 0);
    const Picture day_before = day;
    draw(day);
    CHECK(same(day, day_before) && status().night == 0);
}

void shelter() {
    full_build();
    camera.header = {sizeof camera, KILN_CAMERA_VERSION};
    camera.get_visual = &visual;
    cells.header = {sizeof cells, KILN_QUERIES_CELLS_VERSION};
    cells.cast = &cast;
    CHECK(load() == KILN_OK && !frames && !rays);
    CHECK(set(0, 0, 1, 0) == KILN_OK);
    auto picture = [](float brightness, float exposure, int ms = 20) {
        g_ms += ms;
        Picture p = midnight();
        put(p.eye + 0x24, brightness);
        put(p.eye + 0x3c, exposure);
        put(p.eye + 0x44, 1 / exposure);
        draw(p);
        CHECK(get(p.light + 0x0c) == 0 && get(p.light + 0x40) == 0);  // never pulse the moon to measure it
        CHECK(near(get(p.eye + 0x44), 1 / get(p.eye + 0x3c)));
        return get(p.eye + 0x3c);
    };

    // #459: at midnight the starting vault requests 10.4..11.1 despite being darker than the field.
    roof = Roof::Covered;
    CHECK(near(picture(-8.8f, 11.1f), 11.1f));
    CHECK(near(picture(-8.72f, 10.4f), 10.4f));
    CHECK(frames == 1 && rays == 5 && near(status().eye_limit, 12.4f));
    CHECK(status().reserved[0] == 2 && status().reserved[1] == 0);

    // Same brightness and same standing hold through the door. No step or reversal, also when
    // the game draws every other picture on another thread.
    roof = Roof::Open;
    float previous = status().eye_limit;
    for (int i = 0; i < 125; ++i) {
        if (i % 2) std::thread([&] { picture(-8.5f, 9.5f); }).join();
        else picture(-8.5f, 9.5f);
        const float limit = status().eye_limit;
        CHECK(limit <= previous && previous - limit < 0.8f);
        previous = limit;
    }
    CHECK(near(picture(-7.9f, 6.4f), 3.62337f));
    CHECK(status().reserved[0] == 2 && status().reserved[1] == 100);
    CHECK(near(picture(-7.33f, 2.7f), 2.7f));  // a fire in the open already gives a lower exposure
    CHECK(near(picture(-7.51f, 3.0f), 3.0f));

    // Head back inside. A partially covered view has a limit between the two.
    roof = Roof::Doorway;
    for (int i = 0; i < 100; ++i) picture(-8.8f, 11);
    CHECK(near(status().eye_limit, 3.62337f + (12.4f - 3.62337f) * 0.6f));
    CHECK(status().reserved[1] == 40);
    roof = Roof::Covered;
    for (int i = 0; i < 125; ++i) picture(-8.8f, 11);
    CHECK(near(picture(-8.8f, 11), 11));
    loaded = false;
    CHECK(near(picture(-8.8f, 11, 150), 11));  // one unavailable block must not flash the view
    loaded = true;
    ++world;
    roof = Roof::Open;
    CHECK(near(picture(-8.5f, 9.5f, 250), 3.62337f));  // no carry to another world
    ++world;
    loaded = false;
    CHECK(near(picture(-8.5f, 9.5f, 250), 3.62337f) && status().reserved[0] == 3);
    roof = Roof::Covered;
    loaded = true;
    CHECK(picture(-8.8f, 11, 150) < 7);  // ease back after the camera could not see the cells
    for (int i = 0; i < 100; ++i) picture(-8.8f, 11);
    CHECK(near(status().eye_limit, 12.4f));
    loaded = false;
    for (int i = 0; i < 125; ++i) picture(-8.8f, 11);
    CHECK(status().reserved[0] == 3 && near(status().eye_limit, 3.62337f));
    const int before = frames;
    CHECK(set(0, 0, 1, 0, 5) == KILN_OK);
    CHECK(near(picture(-8.8f, 11, 300), 5) && status().reserved[0] == 1 && frames == before);
    CHECK(g_table->set(nullptr, 0) == KILN_OK);
    Picture p = midnight();
    g_ms += 500;
    draw(p);
    CHECK(frames == before && same(p, midnight()) && !status().drawing);
    // Released hooks do not even read the game's memory.
    call(kLight, 0);
    CHECK(status().available);

    loaded = true;
    roof = Roof::Covered;
    CHECK(set(0, 0, 1, 0) == KILN_OK);
    Picture day = midnight();
    put(day.light + 0x70, 1);
    put(day.light + 0x80, 0);
    draw(day);
    CHECK(frames == before && status().reserved[0] == 0);
    CHECK(near(picture(-8.8f, 11), 11));  // no stale view from before the release
    CHECK(set(0, 0, 0, 0, 2) == KILN_OK);
    p = midnight();
    call(kLight, reinterpret_cast<uintptr_t>(p.light));  // a picture interrupted by release
    CHECK(g_table->set(nullptr, 0) == KILN_OK);
    CHECK(set(1, 1, 1, 1) == KILN_OK);
    p = midnight();
    call(kSky, reinterpret_cast<uintptr_t>(p.factors));
    call(kHistogram, reinterpret_cast<uintptr_t>(p.eye));
    call(kEyeDone, reinterpret_cast<uintptr_t>(p.eye));
    CHECK(same(p, midnight()) && !status().eye_known && status().night == -1);
}

void dead_after(const char* where) {
    const KilnNightLightStatus s = status();
    CHECK(!s.available && !s.fog_available && std::strstr(s.reason, where));
    CHECK(s.moon == 1 && s.sky == 1 && s.ambient == 1 && s.fog_glow == 1 && s.eye_share == 0 && !s.drawing);  // the game's own night
    CHECK(logged(KILN_LOG_ERROR, where));
    CHECK(set(0, 0, 1, 0) == KILN_ERR_UNAVAILABLE);
    Picture p = midnight();
    const Picture untouched = p;
    draw(p);
    CHECK(same(p, untouched));
}

void fault() {
    full_build();
    CHECK(load() == KILN_OK && set(0, 0, 1, 0) == KILN_OK);
    call(kLight, 0x100);  // not memory
    dead_after("the moon light");
    CHECK(std::strstr(status().reason, "a read or a write"));
    CHECK(std::count_if(g_log.begin(), g_log.end(), [](const auto& l) { return l.first == KILN_LOG_ERROR; }) == 1);
}

void fault_later() {
    full_build();
    CHECK(load() == KILN_OK && set(0, 0, 0.5f, 0) == KILN_OK);
    Picture p = midnight();
    call(kLight, reinterpret_cast<uintptr_t>(p.light));
    call(kSky, 0x100);
    dead_after("the sky light");
}

void strange() {
    full_build();
    CHECK(load() == KILN_OK && set(0, 0, 1, 0) == KILN_OK);
    Picture p = midnight();
    put(p.eye + 0x24, NAN);
    const float main = get(p.eye + 0x3c);
    call(kLight, reinterpret_cast<uintptr_t>(p.light));
    call(kEyeDone, reinterpret_cast<uintptr_t>(p.eye));
    CHECK(get(p.eye + 0x3c) == main);
    CHECK(std::strstr(status().reason, "can't be"));
    dead_after("the automatic exposure");
}

void fog_fault() {
    full_build();
    CHECK(load() == KILN_OK && set(0.25f, 0.25f, 1, 0.25f) == KILN_OK);
    Picture p = midnight();
    draw(p);
    call(kFog, 0x100);
    const KilnNightLightStatus s = status();
    CHECK(s.available && !s.fog_available && std::strstr(s.reason, "the fog's glow"));
    CHECK(s.moon == 0.25f && s.fog_glow == 1);
    Picture next = midnight();
    const Picture untouched = next;
    draw(next);
    CHECK(near(get(next.light + 0x0c), 0.025f));  // the other levers go on
    CHECK(std::memcmp(next.fog, untouched.fog, sizeof next.fog) == 0);
}

// set and status from a mod's thread while pictures are drawn (run.sh builds this under TSan too)
void threads() {
    full_build();
    CHECK(load() == KILN_OK && set(0.5f, 0.5f, 1, 0.5f) == KILN_OK);
    std::atomic<bool> stop{false};
    std::thread mod([&] {
        for (int i = 0; !stop.load(); ++i) {
            const float s = static_cast<float>(i % 3) / 2;
            CHECK(set(s, s, 1, s, 0, 0.001f) == KILN_OK);
            KilnNightLightStatus out{};
            out.size = sizeof out;
            CHECK(g_table->status(&out) == KILN_OK);
        }
    });
    for (int i = 0; i < 2000; ++i) {
        Picture p = midnight();
        draw(p);
    }
    stop = true;
    mod.join();
    CHECK(status().available);
}

}  // namespace

int main(int argc, char** argv) {
    const std::map<std::string, void (*)()> scenarios = {
        {"off", off},         {"not_found", not_found}, {"odd_offset", odd_offset}, {"server", server},
        {"no_fog", no_fog},   {"placement", placement}, {"refused", refused},       {"pictures", pictures},
        {"fault", fault},     {"fault_later", fault_later}, {"strange", strange},   {"fog_fault", fog_fault},
        {"threads", threads}, {"shelter", shelter},
    };
    const auto it = argc == 2 ? scenarios.find(argv[1]) : scenarios.end();
    if (it == scenarios.end()) {
        for (const auto& [name, fn] : scenarios) std::printf("%s\n", name.c_str());
        return argc == 2 ? 2 : 0;
    }
    it->second();
    if (g_failed) {
        std::printf("test_service %s: %d check(s) FAILED\n", argv[1], g_failed);
        return 1;
    }
    std::printf("test_service %s: all checks passed\n", argv[1]);
    return 0;
}
