// SPDX-License-Identifier: MIT
// kiln.ui.theme's art cache (game_art.cpp) without the game, a GPU or Wine: the real reader and its worker over the render
// harness's fake game (render_harness/fake_game.h: a synthetic keen::FbUiBundle reflection, kiln.assets' texture_rgba over
// its resources), a fake kiln.ui image registry that records every load and free and can refuse, throw or fail an
// upload, and a clock the test moves. game_art_cache_test.sh builds and runs it. What it proves:
//  - no count refuses a path: past the paths Kiln remembers, a new path is still looked up (the one asked longest ago is
//    forgotten and looked up again when asked), and the paths remembered stay bounded;
//  - forgetting a path keeps its picture: asked again it answers the same handle; aliases (two fields, one texture and
//    border) share a picture, a variant (#grey) and another border have their own, and the borders stay with them;
//  - a handle Kiln answered READY is never freed (KilnUiArt.image: "Kiln owns it for the session"), even at the share;
//  - a picture no caller was handed makes room for a new one at the share; a full share is a temporary FAILED;
//  - temporary failures (a texture not readable yet, the overlay's image budget, out of memory, an upload without a
//    descriptor set) answer FAILED and are tried again when asked after a wait, with no work while they wait; permanent
//    ones (no such field, an unsupported format) stay and cost no work when asked again;
//  - game_art frees an image only outside its lock (the fake's image_free takes it: a deadlock trips the watchdog), and
//    only one no caller holds as READY; a freed handle is never answered again.
// Built with KILN_ART_REAL_REGISTRY (game_art_cache_test.sh's second binary, mode "residency"), the image calls are
// kiln.ui's image registry itself (image_registry_core.h, as style.cpp makes them) over a fake GPU side
// (fake_image_backend.h) with a render thread running frames. That proves, past the share of 384 resident pictures:
//  - every distinct picture gets its own handle and keeps it: the one drawn or asked about longest ago is parked, never
//    freed; a parked picture asked again (or through an alias) is LOADING, then READY under its first handle; one only
//    drawn (a held copy whose path was forgotten) reloads too;
//  - while every resident picture is drawn, a new picture is FAILED for now and a parked one drawn waits, both without
//    decoding anything or parking anything (no thrashing), and they load once pictures go idle;
//  - a reload whose upload gets no descriptor set gives its texture back and reloads later under the same handle;
//  - nothing touches the backend's texture state off the render thread.
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <map>
#include <mutex>
#include <new>
#include <set>
#include <string>
#include <thread>
#include <vector>

#include "fake_game.h"
#ifdef KILN_ART_REAL_REGISTRY
#include "fake_image_backend.h"
#endif
#include "game_art.h"
#include "image_budget.h"
#include "image_registry.h"
#include "theme.h"
#include "ui.h"

namespace {
std::atomic<uint64_t> g_clock{1'000'000};
std::atomic<bool> g_throw_log{false};
std::mutex g_log_mu;
std::vector<std::string> g_logs;
const bool g_verbose = std::getenv("KILN_TEST_VERBOSE") != nullptr;
}  // namespace

// ---- a fake kiln.ui image registry (style.cpp's image_load_rgba / image_state / image_free in the game) ----
namespace fake {
std::mutex mu;
struct Img {
    uint32_t w, h;
    int32_t state;
};
std::map<KilnHandle, Img> live;
std::vector<KilnHandle> freed;
size_t loads = 0;
size_t high_water = 0, dying = 0;       // style.cpp also counts freed images until the backend drains them
bool defer_destroy = false;
size_t budget = 960;                    // the overlay's images: a load past it is refused (0), as image_room_locked does
int32_t upload_state = kui::img::kReady;  // what a new image becomes: kReady, or kFailed (no descriptor set)
bool throw_next = false;                // the next load throws std::bad_alloc (image_load_rgba allocates)
std::atomic<bool> throw_free{false}, pause_load{false}, loading{false}, pause_state{false}, reading_state{false};
KilnHandle next = 5000;                 // never reused, as next_handle()
size_t live_count() {
    std::lock_guard lk(mu);
    return live.size();
}
size_t load_count() {
    std::lock_guard lk(mu);
    return loads;
}
bool was_freed(KilnHandle h) {
    std::lock_guard lk(mu);
    return std::find(freed.begin(), freed.end(), h) != freed.end();
}
}  // namespace fake

#ifdef KILN_ART_REAL_REGISTRY
// ---- kiln.ui's image registry itself over a fake GPU side, and a render thread running frames ----
namespace real {
using Gpu = kui::imgreg::test::FakeGpu;
kui::imgreg::test::Backend backend;
kui::imgreg::Registry<Gpu>& reg() {
    static auto* r = new kui::imgreg::Registry<Gpu>(kui::img::kMaxImages, Gpu{&backend});  // never destroyed (as style.cpp's)
    return *r;
}
std::atomic<KilnHandle> next{5000};  // never reused, as next_handle()
std::atomic<size_t> frees{0};
std::atomic<uint64_t> frames{0};
std::mutex draw_mu;
std::vector<KilnHandle> drawn;  // what a window draws every frame (handles it holds, whatever their paths)
void draw_every_frame(std::vector<KilnHandle> hs) {
    std::lock_guard lk(draw_mu);
    drawn = std::move(hs);
}
uint64_t now();
// The render thread: style_frame_begin's registry step, the frame's draws (image_draw: a wake goes to its owner outside
// the registry's lock), the backend recording the frame.
void render_loop() {
    backend.render = std::this_thread::get_id();
    std::vector<KilnHandle> hs;
    for (;;) {
        reg().frame_begin();
        {
            std::lock_guard lk(draw_mu);
            hs = drawn;
        }
        for (const KilnHandle h : hs)
            if (const auto d = reg().draw(h, now()); d.wake) d.wake(h);
        backend.render_frame();
        ++frames;
        std::this_thread::sleep_for(std::chrono::microseconds(200));
    }
}
bool wait_frames(uint64_t n) {
    const uint64_t until = frames.load() + n;
    const auto end = std::chrono::steady_clock::now() + std::chrono::seconds(5);
    while (frames.load() < until)
        if (std::chrono::steady_clock::now() >= end) return false;
        else std::this_thread::sleep_for(std::chrono::microseconds(200));
    return true;
}
}  // namespace real
#endif

namespace kui {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 7;
std::atomic<bool> g_overlay_failed{false};
void logf(int, const char* fmt, ...) {
    if (g_throw_log) throw std::bad_alloc();  // the core copies each message into its queue
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (g_verbose) std::fprintf(stderr, "[kiln.ui] %s\n", buf);
    std::lock_guard lk(g_log_mu);
    g_logs.emplace_back(buf);
}
uint64_t now_ms() { return g_clock.load(); }
#ifndef KILN_ART_REAL_REGISTRY
KilnHandle image_load_rgba(KilnOwner, const uint8_t* rgba, uint32_t w, uint32_t h) {
    if (fake::pause_load) {
        fake::loading = true;
        fake::pause_load.wait(true);
    }
    std::lock_guard lk(fake::mu);
    if (fake::throw_next) {
        fake::throw_next = false;
        throw std::bad_alloc();
    }
    if (!rgba || !w || !h || fake::live.size() + fake::dying >= fake::budget) return 0;
    const KilnHandle handle = fake::next++;
    fake::live[handle] = {w, h, fake::upload_state};
    fake::high_water = std::max(fake::high_water, fake::live.size());
    ++fake::loads;
    return handle;
}
int32_t image_state(KilnHandle h) {
    std::unique_lock lk(fake::mu);
    const auto it = fake::live.find(h);
    const int32_t state = it == fake::live.end() ? img::kUnknown : it->second.state;
    lk.unlock();
    if (fake::pause_state && !fake::reading_state.exchange(true)) fake::pause_state.wait(true);
    return state;
}
void image_free(KilnHandle h) {
    // game_art must not hold its own lock here (style.cpp's image_free takes kiln.ui's image lock, and a caller drawing
    // under that lock may ask for art): art_status takes game_art's lock, so a free under it never returns
    KilnUiThemeStatus st{};
    st.size = sizeof st;
    art_status(&st);
    if (fake::throw_free.exchange(false)) throw std::bad_alloc();
    std::lock_guard lk(fake::mu);
    if (fake::live.erase(h) && fake::defer_destroy) ++fake::dying;
    fake::freed.push_back(h);
}
// Reloadable images (image_registry.h): this fixture's registry never parks one (every picture counts as drawn just now),
// so the share behaves as when all its pictures are in use. Parking and reloading run against the real registry in
// art_residency_test.cpp.
KilnHandle image_load_rgba_reloadable(KilnOwner owner, const uint8_t* rgba, uint32_t w, uint32_t h, imgreg::Wake) {
    return image_load_rgba(owner, rgba, w, h);
}
bool image_room() {
    std::lock_guard lk(fake::mu);
    return fake::live.size() + fake::dying < fake::budget;
}
bool image_has_idle(KilnOwner) { return false; }
KilnHandle image_park_idle(KilnOwner) { return 0; }
bool image_park_failed(KilnHandle) { return false; }
imgreg::Refill image_refill_rgba(KilnHandle, const uint8_t*, uint32_t, uint32_t) { return imgreg::Refill::unknown; }
imgreg::Peek image_peek(KilnHandle h) {
    std::lock_guard lk(fake::mu);
    const auto it = fake::live.find(h);
    imgreg::Peek p;
    if (it == fake::live.end()) return p;
    p.residency = imgreg::Residency::resident;
    p.state = it->second.state;
    p.reloadable = true;
    return p;
}
imgreg::Stats image_stats() { return {}; }
#else
// The calls as style.cpp makes them over its registry (load_rgba, image_state's wake outside the lock, the refill's copy
// and digest).
KilnHandle image_load_rgba_reloadable(KilnOwner owner, const uint8_t* rgba, uint32_t w, uint32_t h, imgreg::Wake wake) {
    if (!rgba || !w || !h || w > 4096 || h > 4096) return 0;
    std::vector<uint8_t> px(rgba, rgba + static_cast<size_t>(w) * h * 4);
    const img::Rect opaque{0, 0, static_cast<int>(w), static_cast<int>(h)};
    const uint64_t dg = wake ? imgreg::digest(px.data(), px.size()) : 0;
    return real::reg().add_pixels(owner, real::next++, std::move(px), static_cast<int>(w), static_cast<int>(h), opaque, wake, dg,
                                  now_ms());
}
KilnHandle image_load_rgba(KilnOwner owner, const uint8_t* rgba, uint32_t w, uint32_t h) {
    return image_load_rgba_reloadable(owner, rgba, w, h, nullptr);
}
int32_t image_state(KilnHandle h) {
    const auto a = real::reg().state(h, now_ms());
    if (a.wake) a.wake(h);
    return a.state;
}
void image_free(KilnHandle h) {
    ++real::frees;
    real::reg().free(h);
}
bool image_room() { return real::reg().room(); }
bool image_has_idle(KilnOwner owner) { return real::reg().has_idle(owner, now_ms()); }
KilnHandle image_park_idle(KilnOwner owner) { return real::reg().park_idle(owner, now_ms()); }
bool image_park_failed(KilnHandle h) { return real::reg().park_failed(h); }
imgreg::Refill image_refill_rgba(KilnHandle h, const uint8_t* rgba, uint32_t w, uint32_t hh) {
    if (!rgba || !w || !hh || w > 4096 || hh > 4096) return imgreg::Refill::mismatch;
    std::vector<uint8_t> px(rgba, rgba + static_cast<size_t>(w) * hh * 4);
    const uint64_t dg = imgreg::digest(px.data(), px.size());
    return real::reg().refill(h, std::move(px), static_cast<int>(w), static_cast<int>(hh), dg, now_ms());
}
imgreg::Peek image_peek(KilnHandle h) { return real::reg().peek(h); }
imgreg::Stats image_stats() { return real::reg().stats(); }
#endif
}  // namespace kui
#ifdef KILN_ART_REAL_REGISTRY
uint64_t real::now() { return kui::now_ms(); }
#endif

namespace {
using namespace harness;

int g_failures = 0;
void check(bool ok, const char* what) {
    if (ok) return;
    ++g_failures;
    std::fprintf(stderr, "FAIL: %s\n", what);
}

// ---- the fake KilnApi, its kiln.types and kiln.assets counting the work game_art asks of them ----
KilnTypesApi g_types{};
KilnAssetsApi g_assets{};
KilnApi g_kapi{};
std::atomic<size_t> g_field_calls{0}, g_tex_calls{0};
std::atomic<bool> g_list_missing{false}, g_bundle_late{false}, g_bad_mip{false}, g_bad_read{false};
std::atomic<bool> g_bundle_oom{false};
std::atomic<bool> g_more_keys{false}, g_changed_pixels{false};
std::atomic<bool> g_pause_read{false}, g_reading{false};
std::atomic<bool> g_pause_probe{false}, g_probing{false};
std::atomic<size_t> g_bundle_reads{0};
std::atomic<size_t> g_lists{0};
KilnResult KILN_CALL list_bundle(uint32_t type, KilnAssetKey* out, size_t cap, size_t* n) {
    ++g_lists;
    if (g_bundle_oom.exchange(false)) throw std::bad_alloc();
    if (g_list_missing.exchange(false)) return KILN_ERR_UNAVAILABLE;
    if (g_more_keys) {
        *n = 5;
        if (cap < *n) return KILN_ERR_BUFFER_TOO_SMALL;
        for (size_t i = 0; i < *n; ++i) out[i].type = type;
        return KILN_OK;
    }
    return a_list(type, out, cap, n);
}
KilnResult KILN_CALL read_bundle(const KilnAssetKey* key, void* data, size_t cap, size_t* len) {
    ++g_bundle_reads;
    if (!data && g_pause_probe) {
        g_probing = true;
        g_pause_probe.wait(true);
    }
    if (data && g_bundle_late.exchange(false)) return KILN_ERR_NOT_FOUND;
    return a_read(key, data, cap, len);
}
KilnResult KILN_CALL count_field(const KilnType* t, uint32_t i, KilnTypeField* out) {
    ++g_field_calls;
    return ty_field(t, i, out);
}
KilnResult KILN_CALL count_tex(const KilnAssetKey* k, uint32_t min_side, uint8_t* rgba, size_t cap, uint32_t* w, uint32_t* h) {
    ++g_tex_calls;
    if (!rgba && g_pause_probe) {
        g_probing = true;
        g_pause_probe.wait(true);
    }
    if (rgba && g_pause_read) {
        g_reading = true;
        g_pause_read.wait(true);
    }
    if (g_bad_mip) {
        *w = *h = min_side ? 4097 : 4096;
        return rgba ? KILN_ERR_INVALID_ARGUMENT : KILN_ERR_BUFFER_TOO_SMALL;
    }
    if (rgba && g_bad_read) {
        *w = *h = 0;
        return KILN_OK;
    }
    const auto result = a_tex(k, min_side, rgba, cap, w, h);
    if (result == KILN_OK && rgba && cap && g_changed_pixels) rgba[0] ^= 0xff;
    return result;
}
const void* KILN_CALL k_service(KilnStr name, uint32_t) {
    const std::string_view n(name.ptr, name.len);
    if (n == KILN_ASSETS_SERVICE) return &g_assets;
    if (n == KILN_TYPES_SERVICE) return &g_types;
    return nullptr;
}
void install_api() {
    g_types.header = {sizeof(KilnTypesApi), KILN_TYPES_VERSION};
    g_types.type_by_name = &ty_by_name;
    g_types.type_info = &ty_info;
    g_types.type_field = &count_field;
    g_assets.header = {sizeof(KilnAssetsApi), KILN_ASSETS_VERSION};
    g_assets.resource_list = &list_bundle;
    g_assets.resource_read = &read_bundle;
    g_assets.blob_read = &a_blob;
    g_assets.texture_rgba = &count_tex;
    g_kapi.size = sizeof g_kapi;
    g_kapi.abi_version = KILN_ABI_VERSION;
    g_kapi.service = &k_service;
    kui::g_api = &g_kapi;
}

// ---- the synthetic configuration (load_placeholders' types; tiny 2x2 textures) ----
FType *g_bundle, *g_ref, *g_sref, *g_nine, *g_plain;
std::vector<uint8_t> g_bytes(64, 0);
uint64_t g_at = 64;

void guid_of(uint32_t tex, uint8_t g[16]) {
    for (int i = 0; i < 4; ++i) {
        const uint32_t h = fnv1a(("tex" + std::to_string(tex) + "/" + std::to_string(i)).c_str());
        std::memcpy(g + i * 4, &h, 4);
    }
}
// kiln.assets gets texture `tex` (2x2 RGBA8 pixels of its own colour; `format` another keen::PixelFormat)
void put_texture(uint32_t tex, uint8_t format = 37) {
    uint8_t guid[16];
    guid_of(tex, guid);
    Art a;
    a.w = a.h = 2;
    a.rgba.assign(16, static_cast<uint8_t>(tex * 7 + 1));
    put_resource_texture(guid, a);
    G().textures[hex16(guid)][0x31] = format;
}
// A texture field at `path` whose texture is `tex`, with `border` (all 0: a plain UiTexture); `resource`: kiln.assets has
// the texture now (else put_texture later)
void add_art(const std::string& path, uint32_t tex, std::array<float, 4> border = {}, bool resource = true, uint8_t format = 37) {
    const bool sliced = border[0] > 0 || border[1] > 0 || border[2] > 0 || border[3] > 0;
    put_path(path, sliced ? g_nine : g_plain, g_at);
    g_bytes.resize(g_at + 32, 0);
    uint8_t guid[16];
    guid_of(tex, guid);
    std::memcpy(g_bytes.data() + g_at, guid, 16);
    std::memcpy(g_bytes.data() + g_at + 16, border.data(), 16);
    if (resource && !G().textures.count(hex16(guid))) put_texture(tex, format);
    g_at += 32;
}
void add_sound(const std::string& path) {
    put_path(path, g_sref, g_at);
    g_bytes.resize(g_at + 16, 0);
    for (int i = 0; i < 4; ++i) {
        const uint32_t h = fnv1a((path + "#" + std::to_string(i)).c_str());
        std::memcpy(g_bytes.data() + g_at + i * 4, &h, 4);
    }
    g_at += 16;
}
void begin_config() {
    Game& g = G();
    g.source = "game_art_cache_test";
    g_bundle = g.type("keen::FbUiBundle");
    g_bundle->kind = KILN_TYPE_STRUCT;
    g_bundle->hash = kBundleType;
    g_ref = g.type("keen::UiImageReference");
    g_ref->size = 16, g_ref->kind = KILN_TYPE_TYPEDEF;
    g_sref = g.type("keen::SoundContainerReference");
    g_sref->size = 16, g_sref->kind = KILN_TYPE_TYPEDEF;
    FType* f32 = g.type("keen::float32");
    f32->size = 4, f32->kind = KILN_TYPE_F32;
    FType* border = g.type("keen::UiBorder");
    border->size = 16;
    border->fields = {{"left", f32, 0}, {"top", f32, 4}, {"right", f32, 8}, {"bottom", f32, 12}};
    g_nine = g.type("keen::UiNineSliceTexture");
    g_nine->size = 32;
    g_nine->fields = {{"image", g_ref, 0}, {"border", border, 16}};
    g_plain = g.type("keen::UiTexture");
    g_plain->size = 16;
    g_plain->fields = {{"image", g_ref, 0}};
}
void end_config() {
    G().bundle = g_bytes;
    g_bundle->size = static_cast<uint32_t>(g_bytes.size());
}

// ---- asking, as a widget does each frame ----
std::set<KilnHandle> g_ready;  // every handle an answer gave as READY: Kiln's for the session
KilnUiArt ask(const std::string& p) {
    KilnUiArt a{};
    a.size = sizeof a;
    if (kui::art_lookup(p.data(), p.size(), &a) != KILN_OK) {
        std::fprintf(stderr, "art_lookup(%s) refused the path\n", p.c_str());
        ++g_failures;
    }
    if (a.state == KILN_UI_ART_READY) g_ready.insert(a.image);
    return a;
}
// Asks `p` until it answers `want` (at most 5 s of real time; the fake clock does not move); the last answer.
KilnUiArt until(const std::string& p, uint32_t want) {
    KilnUiArt a{};
    const auto end = std::chrono::steady_clock::now() + std::chrono::seconds(5);
    do {
        a = ask(p);
        if (a.state == want) return a;
        std::this_thread::sleep_for(std::chrono::microseconds(200));
    } while (std::chrono::steady_clock::now() < end);
    std::fprintf(stderr, "  %s: state %u, wanted %u\n", p.c_str(), a.state, want);
    return a;
}
// Asks `p` until it is not LOADING (the worker answered it).
KilnUiArt settle(const std::string& p) {
    KilnUiArt a{};
    const auto end = std::chrono::steady_clock::now() + std::chrono::seconds(5);
    do {
        a = ask(p);
        if (a.state != KILN_UI_ART_LOADING) return a;
        std::this_thread::sleep_for(std::chrono::microseconds(200));
    } while (std::chrono::steady_clock::now() < end);
    std::fprintf(stderr, "  %s: still loading\n", p.c_str());
    return a;
}
// Waits (without asking anything) until `pred` holds, at most 5 s.
template <class P>
bool wait_for(P pred) {
    const auto end = std::chrono::steady_clock::now() + std::chrono::seconds(5);
    while (!pred()) {
        if (std::chrono::steady_clock::now() >= end) return false;
        std::this_thread::sleep_for(std::chrono::microseconds(200));
    }
    return true;
}
KilnUiThemeStatus status() {
    KilnUiThemeStatus st{};
    st.size = sizeof st;
    kui::art_status(&st);
    return st;
}
constexpr uint64_t kLater = 60ull * 60 * 1000;  // past any wait game_art keeps before trying a failure again
constexpr size_t kPaths = 4096;                 // the paths game_art remembers (game_art.cpp kMaxPaths)
constexpr size_t kShare = 384;                  // the pictures it holds at once (game_art.cpp kMaxImages)

// ---- the cases, in one process (game_art's state is the session's): the order matters ----

void full_queue_restarts() {
    g_list_missing = true;
    ask("zz.backlog0");
    check(wait_for([] { return status().note[0] != 0; }), "the first bundle read waits");
    for (size_t i = 1; i < kPaths; ++i) ask("zz.backlog" + std::to_string(i));
    g_clock += 5000;
    ask("kiln.a");  // no repeat of any of the 4096 paths in the queue
    check(wait_for([] { return status().data_state == 2; }), "a new path restarts a full queue after a bundle delay");
    settle("zz.backlog4095");  // drain even on a regression
}

void temporary_bundle_failure() {
    g_bundle_late = true;
    ask("kiln.a");
    check(wait_for([] { return status().note[0] != 0; }), "the bundle read failed after the size probe");
    check(status().data_state == 1, "a late bundle is not permanently missing");
    g_clock += 5000;
    check(settle("kiln.a").state == KILN_UI_ART_READY, "a temporary failure of the bundle's second read recovers");
}

// A slow startup can outlast all four quick probes. The field is still unknown, not a permanent miss.
void delayed_bundle() {
    for (int attempt = 0; attempt < 4; ++attempt) {
        const bool oom = attempt == 3;
        g_bundle_oom = oom;
        g_list_missing = !oom && attempt % 2 == 0;
        g_bundle_late = !oom && attempt % 2 == 1;
        const std::string previous = status().note;  // different fault each time
        ask("kiln.a");
        check(wait_for([&] { return status().note != previous; }), "startup probe finished");
        if (!oom) g_clock += 5000;
    }
    check(ask("kiln.a").state == KILN_UI_ART_FAILED, "a startup timeout does not mark a valid field missing");
    size_t probes = 4;
    for (const uint64_t delay : {10000, 20000, 40000, 80000, 160000, 300000}) {
        g_clock += delay - 1;
        check(ask("kiln.fresh").state == KILN_UI_ART_FAILED && g_lists == probes, "all paths wait for the shared deadline");
        g_list_missing = true;
        ++g_clock;
        ask("kiln.fresh");
        ++probes;
        if (!wait_for([&] { return g_lists == probes && status().data_state == 3; })) {
            check(false, "temporary bundle failures continue to retry with bounded backoff");
            return;
        }
    }
    g_clock += 300000;
    ask("kiln.fresh");
    check(wait_for([] { return status().data_state == 2; }), "a later demand can recover the bundle after four failures");
    check(settle("kiln.a").image && settle("kiln.fresh").image, "both earlier and later paths recover");
    check(g_lists == probes + 1 && !status().note[0], "recovery uses one shared probe and clears the note");
}

void malformed_bundle() {
    G().bundle.pop_back();  // shorter than the reflected object
    check(settle("kiln.a").state == KILN_UI_ART_MISSING && status().data_state == 3, "truncated configuration is final");
    g_clock += kLater;
    check(ask("kiln.fresh").state == KILN_UI_ART_MISSING && g_lists == 1, "no retry of malformed data");
}

void extra_bundle_keys() {
    g_more_keys = true;
    ask("kiln.a");
    wait_for([] { return status().data_state == 2 || status().note[0]; });
    check(status().data_state == 2,
          "more than four configuration keys do not leave the same undersized probe retrying forever");
    if (status().data_state == 2) check(settle("kiln.a").image != 0, "the game's first bundle still supplies its picture");
}

// A new missing field behind the current requests is a barrier on the reader's FIFO queue.
void drain() {
    static int n = 0;
    check(settle("zz.barrier" + std::to_string(++n)).state == KILN_UI_ART_MISSING, "worker reached the barrier");
}

void logging_oom() {
    settle("kiln.a");
    {
        std::lock_guard lk(fake::mu);
        fake::throw_next = true;
    }
    g_throw_log = true;
    check(settle("kiln.oom").state == KILN_UI_ART_FAILED, "a load and its warning can both run out of memory");
    g_throw_log = false;
    g_clock += 5000;
    check(until("kiln.oom", KILN_UI_ART_READY).image != 0, "the worker survived and retried the picture");
}

void retirement_during_lookup() {
    const auto held = settle("kiln.fresh");
    uint8_t cue[16];
    check(wait_for([&] { return kui::sound_guid(KILN_UI_SOUND_HOVER, cue); }), "cached a sound before retirement");
    ask("kiln.a");
    drain();
    fake::pause_state = true;
    KilnUiArt late{};
    late.size = sizeof late;
    std::thread reader([&] { kui::art_lookup("kiln.a", 6, &late); });
    check(wait_for([] { return fake::reading_state.load(); }), "paused an unclaimed ready picture before publication");
    {
        auto& gone = kui::gone_owners();
        std::lock_guard lk(gone.mu);
        gone.owners.insert(kui::g_owner);
    }
    fake::pause_state = false;
    fake::pause_state.notify_all();
    reader.join();
    check(!late.image && late.state != KILN_UI_ART_READY, "a lookup racing retirement cannot publish an image");
    KilnUiArt cached{};
    cached.size = sizeof cached;
    check(kui::art_lookup("kiln.fresh", 10, &cached) != KILN_OK && !cached.image, "retired owner stops serving cached pictures");
    check(!kui::sound_guid(KILN_UI_SOUND_HOVER, cue), "retired owner stops serving cached sounds");
    check(wait_for([] { return fake::live_count() == 1; }), "retirement releases unclaimed uploads");
    check(held.image && !fake::was_freed(held.image), "retirement does not reclaim published handles");
}

void pending_churn() {
    for (size_t i = 0; i < kShare - 1; ++i)
        check(settle("share." + std::to_string(i)).image != 0, "all but one slot retained");
    {
        std::lock_guard lk(fake::mu);
        fake::upload_state = kui::img::kWaiting;
        fake::defer_destroy = true;
    }
    // Two widgets competing for the last upload slot, faster than the renderer can upload it.
    const auto loads = fake::load_count();
    for (int frame = 0; frame < 12; ++frame) {
        ask("kiln.a");
        ask("kiln.fresh");
        drain();
        g_clock += 16;
    }
    check(fake::load_count() <= loads + 2, "competing paths do not retire and redecode each other every frame");
    {
        std::lock_guard lk(fake::mu);
        fake::live.rbegin()->second.state = kui::img::kReady;
    }
    check(ask("kiln.a").image || ask("kiln.fresh").image, "one of the competing widgets can claim a drawable picture");
}

// Other owners can fill the overlay before game art reaches its own share. A preload must not
// reserve the last usable slot forever. Race its first claim against the worker's release.
void shared_pressure() {
    const auto held = settle("kiln.fresh");
    ask("kiln.a");
    ask("kiln.alias");
    drain();
    g_clock += 5000;  // the preload has been idle for a full retry interval
    KilnHandle unused;
    {
        std::lock_guard lk(fake::mu);
        unused = fake::live.rbegin()->first;
        fake::budget = 2;
        fake::defer_destroy = true;
    }
    fake::pause_state = true;
    KilnUiArt late{};
    late.size = sizeof late;
    std::thread reader([&] { kui::art_lookup("kiln.alias", 10, &late); });
    check(wait_for([] { return fake::reading_state.load(); }), "paused a claim on the preload");
    check(settle("kiln.after_share").state == KILN_UI_ART_FAILED, "a full overlay delays admission");
    drain();
    fake::pause_state = false;
    fake::pause_state.notify_all();
    reader.join();
    check(fake::was_freed(unused) && !late.image, "shared pressure reclaims an unclaimed preload before a late claim");
    check(!ask("kiln.a").image && !ask("kiln.alias").image, "both displaced aliases back off");
    const auto calls = g_tex_calls.load();
    g_clock += 4999;
    ask("kiln.after_share");
    drain();
    check(g_tex_calls == calls, "no new decode while the overlay is full");
    {
        std::lock_guard lk(fake::mu);
        check(fake::dying == 1 && fake::live.size() == 1, "one deferred release, no budget overshoot");
        fake::dying = 0;
    }
    ++g_clock;
    ask("kiln.after_share");
    drain();
    const auto replacement = ask("kiln.after_share");
    check(replacement.image && replacement.image != unused, "the new picture fits once the renderer drains the release");
    check(held.image && ask("kiln.fresh").image == held.image && !fake::was_freed(held.image), "the published picture stayed live");
}

// Two requests arrive between frames, and a freed image still counts until the next frame.
// Releasing the new upload immediately would put both paths back on the same retry schedule forever.
void last_slot(bool at_share) {
    const size_t capacity = at_share ? kShare : 1;
    for (size_t i = 0; i + 1 < capacity; ++i)
        check(settle("share." + std::to_string(i)).image != 0, "retained the other slots");
    {
        std::lock_guard lk(fake::mu);
        fake::budget = capacity;
        fake::defer_destroy = true;
        fake::upload_state = kui::img::kWaiting;
    }
    for (int attempt = 0; attempt < 3; ++attempt) {
        ask("kiln.a");
        ask("kiln.fresh");
        drain();
        {
            std::lock_guard lk(fake::mu);
            fake::dying = 0;
            for (auto& [h, img] : fake::live) img.state = kui::img::kReady;
        }
        g_clock += 16;
        if (ask("kiln.a").image || ask("kiln.fresh").image) return;
        g_clock += 5000 << attempt;
    }
    check(false, "one widget can draw when the shared overlay has a single slot left");
}

void upload_race_and_backoff() {
    {
        std::lock_guard lk(fake::mu);
        fake::upload_state = kui::img::kWaiting;
    }
    ask("kiln.wait");
    ask("kiln.wait_alias");
    drain();
    const auto waiting = ask("kiln.wait");
    check(waiting.state == KILN_UI_ART_LOADING && !waiting.image, "pending uploads do not expose a handle");
    fake::pause_state = true;
    KilnUiArt concurrent{};
    concurrent.size = sizeof concurrent;
    std::thread reader([&] { kui::art_lookup("kiln.wait", 9, &concurrent); });
    check(wait_for([] { return fake::reading_state.load(); }), "paused a lookup after observing an upload");
    KilnHandle handle;
    {
        std::lock_guard lk(fake::mu);
        handle = fake::live.rbegin()->first;
        fake::live.at(handle).state = fake::upload_state = kui::img::kFailed;
    }
    check(ask("kiln.wait_alias").state == KILN_UI_ART_FAILED, "another caller observes the failed upload");
    fake::pause_state = false;
    fake::pause_state.notify_all();
    reader.join();
    check(!concurrent.image, "a late answer never hands out the retired handle");
    drain();
    check(fake::was_freed(handle), "failed upload retired");
    const size_t loads = fake::load_count();
    g_clock += 5000;
    ask("kiln.wait");
    ask("kiln.wait_alias");
    drain();
    check(ask("kiln.wait").state == KILN_UI_ART_FAILED, "second upload fails too");
    drain();
    check(fake::load_count() == loads + 1, "both aliases retry with a single upload");
    g_clock += 9999;
    ask("kiln.wait_alias");
    drain();
    check(fake::load_count() == loads + 1, "two failed uploads wait ten seconds before another try");
    {
        std::lock_guard lk(fake::mu);
        fake::upload_state = kui::img::kReady;
    }
    ++g_clock;
    ask("kiln.wait");
    drain();
    const KilnUiArt recovered = ask("kiln.wait");
    check(recovered.state == KILN_UI_ART_READY && recovered.image != handle, "upload recovers after the doubled wait");
    const auto alias = until("kiln.wait_alias", KILN_UI_ART_READY);
    check(alias.state == KILN_UI_ART_READY && alias.image == recovered.image, "both aliases share the recovered handle");
    g_clock += kLater;
}

void malformed() {
    const auto longest = std::string(255, 'a') + "#grey";
    check(kui::art::valid_path(longest) && !kui::art::valid_path("a" + longest), "255-byte field plus variant is the maximum");
    const size_t tex = g_tex_calls.load();
    g_bad_mip = true;
    check(settle("kiln.mip").state == KILN_UI_ART_FAILED, "oversized mip is refused");
    g_bad_mip = false;
    check(g_tex_calls == tex + 2, "invalid mip dimensions are rejected before allocating and reading pixels");
    g_bad_read = true;
    check(settle("kiln.bad_read").state == KILN_UI_ART_FAILED, "invalid dimensions from a successful read are refused");
    g_bad_read = false;
    const size_t after = g_tex_calls.load();
    g_clock += kLater;
    ask("kiln.bad_read");
    ask("kiln.mip");
    drain();
    check(g_tex_calls == after, "malformed dimensions stay failed");
}

// The provider may return after the bounded wait. An interrupted size probe must
// not then start another provider call for the payload while the process exits.
void exit_during_probe(bool bundle) {
    if (!bundle) settle("kiln.fresh");
    const size_t before = g_tex_calls;
    g_pause_probe = true;
    ask("kiln.a");
    check(wait_for([] { return g_probing.load(); }), "provider entered the size probe");
    ask("kiln.wait");
    const auto start = std::chrono::steady_clock::now();
    kui::art_exit();
    const auto elapsed = std::chrono::steady_clock::now() - start;
    check(elapsed >= std::chrono::milliseconds(200) && elapsed < std::chrono::seconds(2),
          "an outstanding provider gets a bounded cooperative wait");
    g_pause_probe = false;
    g_pause_probe.notify_all();
    kui::art_exit();  // wait for that call to return and cleanup to finish
    check(g_bundle_reads == (bundle ? 1u : 2u), "no bundle payload read starts after exit");
    check(g_tex_calls == before + (bundle ? 0u : 1u), "no texture decode starts after exit");
    check(fake::live_count() == (bundle ? 0u : 1u), "no new or queued picture is admitted during exit");
}

void cancellation(std::string_view mode) {
    fake::pause_load = true;
    ask("kiln.a");
    check(wait_for([] { return fake::loading.load(); }), "an image is being registered");
    ask("kiln.fresh");
    if (mode == "exit") {
        kui::art_exit();  // no more frames or owner callbacks, registration still in flight
    } else if (mode == "retire") {
        auto& gone = kui::gone_owners();
        std::lock_guard lk(gone.mu);
        gone.owners.insert(kui::g_owner);
    } else {
        kui::g_overlay_failed = true;  // overlay_turned_off: no further frames this session
    }
    fake::pause_load = false;
    fake::pause_load.notify_all();
    if (mode == "exit") kui::art_exit();
    check(wait_for([] { return fake::load_count() && !fake::live_count(); }), "cancelled registration released");
    check(fake::load_count() == 1 && !status().art_ready, "no queued picture loaded or published after cancellation");
}

// Two fields of one texture and border share a picture; a variant and another border have their own; borders stay.
KilnUiArt g_a;
void aliases_and_variants() {
    g_a = until("kiln.a", KILN_UI_ART_READY);
    const KilnUiArt alias = until("kiln.alias", KILN_UI_ART_READY);
    const KilnUiArt grey = until("kiln.a#grey", KILN_UI_ART_READY);
    const KilnUiArt other = until("kiln.other_border", KILN_UI_ART_READY);
    check(g_a.state == KILN_UI_ART_READY && g_a.image, "kiln.a loads");
    check(alias.image == g_a.image, "an alias (same texture and border) answers the same picture");
    check(grey.image && grey.image != g_a.image, "a #grey variant is a picture of its own");
    check(other.image && other.image != g_a.image, "the same texture with another border is a picture of its own");
    float b[4] = {};
    check(kui::art_border(g_a.image, b) && b[0] == 0.25f, "art_border: kiln.a's border");
    check(kui::art_border(other.image, b) && b[0] == 0.125f, "art_border: kiln.other_border's border");
    check(fake::load_count() == 3, "three pictures for four paths");
    const auto edge = settle("kiln.edge");
    const auto close = settle("kiln.close_edge");
    check(edge.image && edge.image != close.image && close.image, "adjacent floats on the last edge do not alias");
    check(settle("kiln.zero_edge").image == edge.image, "negative and positive zero name the same border");
}

// Paths past the ones remembered are still looked up; the remembered ones stay bounded; a forgotten path keeps its picture.
void paths_past_the_remembered_ones() {
    const size_t loads = fake::load_count();
    const size_t n = kPaths + 300;
    for (size_t first = 0; first < n; first += 256) {
        const size_t last = std::min(n, first + 256);
        for (size_t i = first; i < last; ++i) ask("zz.gone" + std::to_string(i));
        for (size_t i = first; i < last; ++i) settle("zz.gone" + std::to_string(i));
    }
    const KilnUiArt fresh = until("kiln.fresh", KILN_UI_ART_READY);
    check(fresh.state == KILN_UI_ART_READY, "a new path past 4096 others is still looked up (not MISSING for good)");
    const KilnUiThemeStatus st = status();
    check(st.art_ready + st.art_missing <= kPaths, "the paths remembered stay bounded");
    const KilnUiArt again = until("kiln.a", KILN_UI_ART_READY);
    check(again.image == g_a.image, "a path asked again after many others answers its same picture");
    check(until("kiln.alias", KILN_UI_ART_READY).image == g_a.image, "its alias too");
    check(fake::load_count() == loads + 1, "no picture loaded again (only kiln.fresh's is new)");
    check(kui::image_state(g_a.image) == kui::img::kReady && !fake::was_freed(g_a.image), "kiln.a's picture was never freed");
    uint8_t cue[16];
    check(wait_for([&] { return kui::sound_guid(KILN_UI_SOUND_HOVER, cue); }), "a sound still answers after the paths moved");
    // a permanent miss costs nothing when asked again, now or much later
    check(settle("zz.never").state == KILN_UI_ART_MISSING, "a field this build lacks is MISSING");
    const size_t fields = g_field_calls.load();
    for (int i = 0; i < 100; ++i) ask("zz.never");
    g_clock += kLater;
    for (int i = 0; i < 100; ++i) check(ask("zz.never").state == KILN_UI_ART_MISSING, "a miss stays MISSING");
    check(g_field_calls.load() == fields, "a miss is not looked up again");
}

// A texture not readable yet, the overlay's budget, out of memory and an upload without a descriptor set: FAILED for now,
// tried again when asked after a wait; an unsupported format is FAILED for good.
void temporary_failures() {
    // not readable yet (kiln.assets: no such resource, or before the game opened its content index)
    check(settle("kiln.late").state == KILN_UI_ART_FAILED, "a texture not readable answers FAILED");
    const size_t tex = g_tex_calls.load();
    for (int i = 0; i < 50; ++i) ask("kiln.late");
    check(g_tex_calls.load() == tex, "no new read while it waits");
    for (const uint64_t wait : {5000, 10000, 20000, 40000, 80000, 160000, 300000, 300000}) {
        const auto calls = g_tex_calls.load();
        g_clock += wait - 1;
        ask("kiln.late");
        drain();
        check(g_tex_calls == calls, "a temporary read failure waits until the deadline");
        ++g_clock;
        ask("kiln.late");
        drain();
        check(g_tex_calls == calls + 1, "the delay doubles up to five minutes and retries once when due");
    }
    check(settle("kiln.late#grey").state == KILN_UI_ART_FAILED, "the missing variant also waits");
    put_texture(2);
    const auto recovered = settle("kiln.late_alias");
    const size_t reads = g_tex_calls.load();
    const auto again = ask("kiln.late");
    check(recovered.image && again.image == recovered.image, "a recovered alias ends even a five-minute wait for the same picture");
    check(!ask("kiln.late#grey").image && g_tex_calls == reads, "the variant stays separate and no retry decoded pixels");
    g_clock += 5000;
    const auto variant = until("kiln.late#grey", KILN_UI_ART_READY);
    check(variant.image && variant.image != recovered.image, "a texture readable later loads when asked again after the wait");

    // the overlay's image budget is full
    fake::budget = fake::live_count();
    check(settle("kiln.budget").state == KILN_UI_ART_FAILED, "a full overlay answers FAILED");
    fake::budget = 960;
    g_clock += kLater;
    check(until("kiln.budget", KILN_UI_ART_READY).state == KILN_UI_ART_READY, "it loads once the overlay has room");

    // out of memory making the image
    {
        std::lock_guard lk(fake::mu);
        fake::throw_next = true;
    }
    check(settle("kiln.oom").state == KILN_UI_ART_FAILED, "out of memory answers FAILED");
    g_clock += kLater;
    check(until("kiln.oom", KILN_UI_ART_READY).state == KILN_UI_ART_READY, "it loads when asked again");

    // uploaded without a descriptor set (image state failed: "never drawn; free it")
    {
        std::lock_guard lk(fake::mu);
        fake::upload_state = kui::img::kFailed;
    }
    const size_t before = fake::load_count();
    const KilnUiArt failed = settle("kiln.nodesc");
    check(failed.state == KILN_UI_ART_FAILED, "an upload without a descriptor set answers FAILED");
    check(fake::load_count() == before + 1, "it was loaded once");
    KilnHandle dead = 0;
    {
        std::lock_guard lk(fake::mu);
        for (const auto& [h, im] : fake::live)
            if (im.state == kui::img::kFailed) dead = h;
        if (!dead && !fake::freed.empty()) dead = fake::freed.back();
    }
    check(dead && wait_for([&] { return fake::was_freed(dead); }), "the worker frees it (it never drew)");
    check(!g_ready.count(dead), "it was never answered READY");
    {
        std::lock_guard lk(fake::mu);
        fake::upload_state = kui::img::kReady;
    }
    g_clock += kLater;
    const KilnUiArt retried = until("kiln.nodesc", KILN_UI_ART_READY);
    check(retried.state == KILN_UI_ART_READY && retried.image != dead, "loaded again, with a new handle");

    // an unsupported pixel format: FAILED for good, never read again
    check(settle("kiln.bc2").state == KILN_UI_ART_FAILED, "an unsupported format answers FAILED");
    const size_t tex2 = g_tex_calls.load();
    g_clock += kLater;
    for (int i = 0; i < 20; ++i) check(ask("kiln.bc2").state == KILN_UI_ART_FAILED, "it stays FAILED");
    drain();
    check(g_tex_calls.load() == tex2, "an unsupported format is not read again");
}

// The share: handed-out pictures stay; one nobody was handed makes room; a full share is FAILED for now.
void the_share() {
    // Two paths poll this picture while it is waiting. No answer has handed its handle out.
    const size_t live0 = fake::live_count();
    {
        std::lock_guard lk(fake::mu);
        fake::upload_state = kui::img::kWaiting;
    }
    ask("kiln.unhanded");
    ask("kiln.unhanded_alias");
    drain();
    check(ask("kiln.unhanded").state == KILN_UI_ART_LOADING && !ask("kiln.unhanded_alias").image, "a polled upload is still pending");
    check(wait_for([&] { return fake::live_count() == live0 + 1; }), "kiln.unhanded loads on the worker");
    KilnHandle unhanded = 0;
    {
        std::lock_guard lk(fake::mu);
        unhanded = fake::live.rbegin()->first;
        fake::upload_state = fake::live.at(unhanded).state = kui::img::kReady;
    }
    for (int i = 0; fake::live_count() < kShare && i < 400; ++i)
        if (until("share." + std::to_string(i), KILN_UI_ART_READY).state != KILN_UI_ART_READY) {
            check(false, "a share picture loads");
            break;
        }
    check(fake::live_count() == kShare, "the share is full");
    g_clock += 5000;  // make the unclaimed upload eligible for replacement
    float b[4];
    check(kui::art_border(unhanded, b) && b[0] == 0.125f, "the pending picture had a border");
    check(settle("kiln.invalid").state == KILN_UI_ART_FAILED, "unsupported art at capacity fails");
    check(!fake::was_freed(unhanded), "a malformed texture does not discard a valid picture");
    // An alias lookup has sampled kReady in the registry but has yet to claim the picture. Eviction wins
    // this race. Even a throwing image_free must retain its slot and be retried before the next admission.
    fake::reading_state = false;
    fake::pause_state = true;
    KilnUiArt late{};
    late.size = sizeof late;
    std::thread reader([&] {
        constexpr std::string_view alias = "kiln.unhanded_alias";
        kui::art_lookup(alias.data(), alias.size(), &late);
    });
    check(wait_for([] { return fake::reading_state.load(); }), "paused an alias just before publication");
    fake::throw_free = true;
    check(settle("kiln.after_share").state == KILN_UI_ART_FAILED, "a failed release prevents the replacement");
    fake::pause_state = false;
    fake::pause_state.notify_all();
    reader.join();
    check(!late.image && late.state != KILN_UI_ART_READY, "a stale ready sample cannot publish a retired handle");
    check(!fake::was_freed(unhanded) && fake::live_count() == kShare, "the old slot is still occupied");
    {
        std::lock_guard lk(fake::mu);
        fake::defer_destroy = true;
        fake::budget = kShare;  // other overlay users occupy the rest
    }
    g_clock += 5000;
    ask("kiln.after_share");
    drain();
    check(fake::was_freed(unhanded) && fake::live_count() == kShare - 1, "release retried and the dying image still costs a slot");
    {
        std::lock_guard lk(fake::mu);
        fake::dying = 0;  // the renderer has now destroyed the old image
        fake::budget = 960;
        fake::defer_destroy = false;
    }
    g_clock += 10000;
    const KilnUiArt after = until("kiln.after_share", KILN_UI_ART_READY);
    check(after.state == KILN_UI_ART_READY, "a new picture at a full share takes the place of one nobody was handed");
    check(fake::was_freed(unhanded), "the picture nobody was handed is freed");
    check(fake::live_count() == kShare, "the share stays bounded");
    check(g_ready.size() == kShare, "384 distinct retained READY handles fill the share");
    const size_t tex = g_tex_calls.load();
    const KilnUiArt full = settle("kiln.after_share2");
    check(full.state == KILN_UI_ART_FAILED, "past the share with every picture handed out: FAILED for now");
    g_clock += kLater;
    ask("kiln.after_share2");
    drain();
    check(ask("kiln.after_share2").state == KILN_UI_ART_FAILED, "and still FAILED while nothing makes room");
    check(g_tex_calls == tex, "no pixel work for excess pictures when every handle is retained");
    check(fake::live_count() == kShare, "nothing handed out was freed to make room");
    // the forgotten path never answers the freed handle
    const KilnUiArt back = settle("kiln.unhanded");
    check(back.image != unhanded, "a freed handle is never answered again");
    check(settle("kiln.unhanded_alias").image == 0, "its alias does not return the freed handle");
    check(!kui::art_border(unhanded, b), "a freed picture has no border record");
    {
        std::lock_guard lk(fake::mu);
        check(fake::high_water == kShare, "no more than 384 simultaneous live registrations, even during a failed release");
        check(std::count(fake::freed.begin(), fake::freed.end(), unhanded) == 1, "one successful release across both aliases");
    }
}

void handed_out_handles_stay() {
    size_t freed_ready = 0;
    for (KilnHandle h : g_ready)
        if (fake::was_freed(h)) ++freed_ready;
    check(freed_ready == 0, "no handle answered READY was ever freed");
    size_t gone = 0;
    for (KilnHandle h : g_ready)
        if (kui::image_state(h) != kui::img::kReady) ++gone;
    check(gone == 0, "every handle answered READY still draws");
}

#ifdef KILN_ART_REAL_REGISTRY
// ---- the real registry: past the share, pictures park and reload under their handles ----
constexpr size_t kMany = 640;  // distinct pictures in a session: well past the share
std::string many(size_t i) { return "many." + std::to_string(i); }
// What is not drawn or asked about now goes idle (kiln.ui's kIdleMs and kIdleFrames)
void let_idle() {
    g_clock += kui::imgreg::kIdleMs + 1000;
    check(real::wait_frames(kui::imgreg::kIdleFrames + 2), "frames run");
}
bool drawable(KilnHandle h) {
    const kui::imgreg::Peek p = kui::image_peek(h);
    return p.residency == kui::imgreg::Residency::resident && p.state == kui::img::kReady;
}
bool parked(KilnHandle h) { return kui::image_peek(h).residency == kui::imgreg::Residency::parked; }

// Use the full shared overlay. Replace unclaimed preloads, switch a page
// and switch back by drawing saved copies alone. Drive the renderer here
// so the worker always finishes before the next backend pass.
void turnover() {
    constexpr size_t batch = kui::img::kUploadsPerFrame;
    auto& reg = real::reg();
    real::backend.render = std::this_thread::get_id();
    kui::img::FrameProgress progress{};
    auto frames = [&](size_t n) {
        while (n--) {
            ++progress.serial;
            reg.frame_begin(nullptr, progress);
            real::backend.render_frame();
        }
    };
    for (size_t i = 0; i < kShare; ++i) ask(many(i));
    drain();
    frames(kShare / batch + 2);
    std::vector<KilnHandle> active;
    for (size_t i = batch; i < kShare; ++i) active.push_back(ask(many(i)).image);
    for (size_t i = kShare; i < kui::img::kMaxImages; ++i)
        check(reg.add_record(11, real::next++, 16, 16, kui::imgreg::Kind::texture) != 0, "fill remaining overlay slots");

    std::array<KilnHandle, batch> saved{}, page{};
    for (const size_t base : {kShare, kShare + batch, size_t{0}}) {
        const bool preload = base == kShare;
        progress.completed = progress.serial - 1;  // hold the previous page's last draw
        g_clock += 5000;  // unclaimed uploads can give up their slots
        frames(kui::imgreg::kIdleFrames);
        const auto start = g_clock.load();
        size_t ready = 0, reads = 0;
        do {
            for (const auto h : active) check(reg.draw(h, g_clock).tex, "active picture stayed drawable");
            ready = 0;
            for (size_t i = 0; i < batch; ++i) {
                page[i] = base ? ask(many(base + i)).image : saved[i];
                auto d = reg.draw(page[i], g_clock);
                if (d.wake) d.wake(page[i]);
                if (d.tex) ++ready;
            }
            if (ready == batch) break;
            // At most one path between consecutive reloads. Drain both queues.
            for (size_t i = 0; i < batch; ++i) ask("barrier." + std::to_string(g_clock + i));
            drain();
            if (g_clock == start) reads = g_tex_calls;
            if (!preload && g_clock - start < 1000) {
                check(!reg.room() && g_tex_calls == reads, "no early release or repeated decode during the held draw");
            } else progress.completed = progress.serial;
            frames(5);
            g_clock += kui::imgreg::kWakeGapMs;
        } while (g_clock - start < 60000);
        std::printf("  turnover: %zu/%zu %s after %llu ms, %zu slots free\n", ready, batch,
                    preload ? "replacing preloads" : base ? "new pictures" : "held pictures",
                    static_cast<unsigned long long>(g_clock - start), kui::img::kMaxImages - reg.stats().slots);
        check(ready == batch, "ordinary retirement cannot leave pictures blank for a minute");
        check(reg.stats().slots == kui::img::kMaxImages && real::frees == batch, "only unclaimed preloads freed");
        if (ready != batch) return;
        if (preload) saved = page;
        else for (const auto h : saved) check(base ? parked(h) : drawable(h), "original handles park and return");
    }
}

// Hold every overlay slot but two with records owned outside game art. Switching the
// second visible picture must still work in both directions, on lookup and draw alone.
void resident_pressure() {
    for (size_t i = 2; i < kui::img::kMaxImages; ++i)
        check(real::reg().add_record(11, real::next++, 16, 16, kui::imgreg::Kind::texture) != 0, "reserve another owner's image");
    const auto keep = settle("kiln.fresh").image;
    const auto old = settle("kiln.a").image;
    check(keep && old && !real::reg().room(), "two pictures fill the overlay");
    real::draw_every_frame({keep});
    let_idle();
    auto next = settle("kiln.other_border");
    drain();
    real::wait_frames(8);
    if (!next.image) {
        g_clock += 5000;
        ask("kiln.other_border");
        drain();
        real::wait_frames(8);
        next = ask("kiln.other_border");
    }
    check(next.image && next.image != old && parked(old), "an idle published picture makes room below the art share");
    if (!next.image) return;
    for (size_t i = 0; i <= kPaths; ++i) ask("gone." + std::to_string(i));
    drain();
    let_idle();
    real::draw_every_frame({keep, old});
    real::wait_frames(10);
    drain();
    real::wait_frames(8);
    g_clock += 5000;
    check(wait_for([&] { return drawable(old); }), "a draw-only wake can reclaim an idle slot below the share");
    check(parked(next.image) && drawable(keep) && settle("kiln.alias").image == old && settle("kiln.a").image == old,
          "unchanged active image, alias and forgotten nine-slice path");
    float border[4]{};
    check(kui::art_border(old, border) && border[0] == 0.25f && kui::art_border(next.image, border) && border[0] == 0.125f,
          "the two nine-slice borders survive parking");
    check(kui::image_stats().slots == kui::img::kMaxImages && real::frees == 0, "all other slots kept");

    // Stop in an asset read. Neither a queued path nor the returning reload may
    // displace a published picture once the UI service is exiting.
    real::draw_every_frame({keep});
    let_idle();
    const auto at_exit = kui::image_stats();
    g_pause_read = true;
    real::draw_every_frame({keep, next.image});
    check(wait_for([] { return g_reading.load(); }), "draw-only reload started");
    ask("kiln.wait");
    kui::art_exit();
    g_pause_read = false;
    g_pause_read.notify_all();
    kui::art_exit();
    g_clock += kLater;
    real::wait_frames(8);
    const auto after_exit = kui::image_stats();
    check(after_exit.parks == at_exit.parks && after_exit.refills == at_exit.refills && parked(next.image),
          "a late completion after exit does not evict or refill any picture");
    KilnUiArt late{};
    late.size = sizeof late;
    check(kui::art_lookup("kiln.a", 6, &late) == KILN_ERR_UNAVAILABLE && !late.image, "shutdown rejects further lookups");
}

void residency() {
    std::vector<KilnHandle> hs(kMany);
    for (size_t i = 0; i < kMany; ++i) {
        if (i == kShare) let_idle();  // the first share's pictures were not used since
        const KilnUiArt a = until(many(i), KILN_UI_ART_READY);
        if (a.state != KILN_UI_ART_READY) {
            std::fprintf(stderr, "  picture %zu did not load\n", i);
            check(false, "every picture loads, past the share too");
            return;
        }
        hs[i] = a.image;
    }
    check(std::set<KilnHandle>(hs.begin(), hs.end()).size() == kMany, "every distinct picture has its own handle");
    check(wait_for([] { return kui::image_stats().parked == kMany - kShare; }), "the pictures used longest ago were parked");
    check(parked(hs[0]) && drawable(hs[kMany - 1]) && real::frees == 0, "parked, never freed; the newest resident");
    const KilnUiThemeStatus st = status();
    check(st.art_ready == kShare && st.art_missing == 0, "the status counts the drawable pictures only");

    let_idle();
    const auto before_bad = kui::image_stats();
    check(settle("kiln.invalid").state == KILN_UI_ART_FAILED, "a malformed replacement fails");
    check(kui::image_stats().parks == before_bad.parks, "a malformed replacement cannot evict an idle picture");

    // Overrides can be removed. While the source differs, never substitute its new
    // pixels or evict a good picture. When the original returns, the same handle works.
    g_changed_pixels = true;
    ask(many(5));
    drain();
    drain();
    check(parked(hs[5]) && kui::image_stats().parks == before_bad.parks, "a changed digest never displaces another picture");
    check(ask(many(5)).state == KILN_UI_ART_FAILED, "a refused reload reports failure");
    g_changed_pixels = false;
    g_clock += 5000;
    ask(many(5));
    drain();
    drain();
    real::wait_frames(8);
    check(drawable(hs[5]) && ask(many(5)).image == hs[5], "the original pixels can return after an override was removed");

    // asked again: LOADING, then READY under its first handle, decoded once
    let_idle();
    size_t tex = g_tex_calls.load();
    check(ask(many(0)).state == KILN_UI_ART_LOADING, "a parked picture asked again is loading");
    check(until(many(0), KILN_UI_ART_READY).image == hs[0], "then ready under its first handle");
    check(g_tex_calls == tex + 1, "decoded once, at its own level");
    check(wait_for([] { return kui::image_stats().parked == kMany - kShare; }), "another idle picture made room");
    // an alias of a parked picture shares it
    check(parked(hs[1]), "many.1 is parked");
    check(until("many.alias1", KILN_UI_ART_READY).image == hs[1], "an alias reloads the parked picture under its handle");

    // only drawn (a held copy), its path forgotten: it reloads too, and its path looked up again finds it
    check(parked(hs[2]), "many.2 is parked");
    for (size_t i = 0; i <= kPaths; ++i) ask("gone." + std::to_string(i));
    drain();
    real::draw_every_frame({hs[2]});
    check(wait_for([&] { return drawable(hs[2]); }), "a parked picture only drawn reloads");
    check(until(many(2), KILN_UI_ART_READY).image == hs[2], "its forgotten path finds the same handle");

    // every resident picture drawn each frame (more than the share is in use): nothing parks, nothing decodes
    std::vector<KilnHandle> resident;
    check(wait_for([&] {
              resident.clear();
              for (const KilnHandle h : hs)
                  if (drawable(h)) resident.push_back(h);
              return resident.size() == kShare;
          }),
          "the share is full");
    const KilnHandle wanted = hs[3];
    check(parked(wanted), "many.3 is parked");
    resident.push_back(wanted);
    real::draw_every_frame(resident);
    let_idle();
    const auto before = kui::image_stats();
    tex = g_tex_calls.load();
    check(settle("over.0").state == KILN_UI_ART_FAILED, "a new picture while every resident one is drawn: FAILED for now");
    for (int i = 0; i < 4; ++i) {  // the parked one drawn again and again
        g_clock += kui::imgreg::kWakeGapMs;
        real::wait_frames(2);
    }
    drain();
    const auto during = kui::image_stats();
    check(g_tex_calls == tex && during.parks == before.parks && during.refills == before.refills && parked(wanted),
          "while all are in use: no decoding, no parking, no reload (no thrashing)");
    // drawn less: it reloads after its wait, under its handle
    real::draw_every_frame({wanted});
    let_idle();
    g_clock += 5000;
    check(wait_for([&] { return drawable(wanted); }), "once others are idle the drawn picture reloads");
    g_clock += 5000;
    check(until("over.0", KILN_UI_ART_READY).state == KILN_UI_ART_READY, "and the new picture loads when asked later");

    // a reload whose upload gets no descriptor set: given back, reloaded later under the same handle
    const KilnHandle lost = hs[4];
    check(parked(lost), "many.4 is parked");
    let_idle();
    const auto prior_refills = kui::image_stats().refills;
    real::backend.no_set = true;
    real::draw_every_frame({lost});
    check(wait_for([&] { return kui::image_stats().refills > prior_refills && parked(lost); }),
          "the reload really tried to upload, got no descriptor and gave its texture back");
    real::backend.no_set = false;
    g_clock += 6000;  // past its reload's wait
    check(wait_for([&] { return drawable(lost); }), "then reloads under its handle");
    real::draw_every_frame({});
    check(real::frees == 0, "no handed-out picture was ever freed");
    check(real::backend.foreign == 0, "nothing touched the backend's texture state off the render thread");
    const auto end = kui::image_stats();
    std::printf("  residency: %zu handles, %zu parked, %zu textured; records %zu bytes, textures %zu bytes; %llu parks, %llu "
                "refills, %llu wakes, %llu uploads\n",
                end.live, end.parked, end.textured, end.record_bytes, end.texture_bytes,
                static_cast<unsigned long long>(end.parks), static_cast<unsigned long long>(end.refills),
                static_cast<unsigned long long>(end.wakes), static_cast<unsigned long long>(end.uploads));
}
#endif

}  // namespace

int main(int argc, char** argv) {
    std::atomic<bool> done{false};
    std::thread([&done] {
        for (int i = 0; i < 1800 && !done.load(); ++i) std::this_thread::sleep_for(std::chrono::milliseconds(100));
        if (!done.load()) {
            std::fprintf(stderr, "game_art_cache_test: timed out (a deadlock: an image freed under game_art's lock?)\n");
            std::_Exit(3);
        }
    }).detach();

    install_api();
    begin_config();
    add_art("kiln.a", 1, {0.25f, 0.25f, 0.25f, 0.25f});
    add_art("kiln.alias", 1, {0.25f, 0.25f, 0.25f, 0.25f});
    add_art("kiln.other_border", 1, {0.125f, 0.125f, 0.125f, 0.125f});
    add_art("kiln.edge", 1, {0.0f, 0.25f, 0.25f, 0.25f});
    add_art("kiln.close_edge", 1, {0.0f, 0.25f, 0.25f, std::nextafter(0.25f, 1.0f)});
    add_art("kiln.zero_edge", 1, {-0.0f, 0.25f, 0.25f, 0.25f});
    add_art("kiln.fresh", 7);
    add_art("kiln.late", 2, {}, false);
    add_art("kiln.late_alias", 2, {}, false);
    add_art("kiln.budget", 3);
    add_art("kiln.oom", 4);
    add_art("kiln.nodesc", 5);
    add_art("kiln.wait", 8);
    add_art("kiln.wait_alias", 8);
    add_art("kiln.mip", 9);
    add_art("kiln.bad_read", 10);
    add_art("kiln.invalid", 11, {}, true, 135);
    add_art("kiln.bc2", 6, {}, true, 135);  // BC2: kiln.assets refuses it (INVALID_ARGUMENT)
    add_art("kiln.unhanded", 600, {0.125f, 0.125f, 0.125f, 0.125f});
    add_art("kiln.unhanded_alias", 600, {0.125f, 0.125f, 0.125f, 0.125f});
    add_art("kiln.after_share", 601);
    add_art("kiln.after_share2", 602);
    for (int i = 0; i < 400; ++i) add_art("share." + std::to_string(i), 100 + i);
#ifdef KILN_ART_REAL_REGISTRY
    for (size_t i = 0; i < kMany; ++i) add_art(many(i), static_cast<uint32_t>(1000 + i));
    add_art("many.alias1", 1001);
    add_art("over.0", 3000);
    if (argc != 2 || std::string_view(argv[1]) != "turnover") std::thread(&real::render_loop).detach();
#endif
    for (const char* s : kui::art::kSoundPaths) add_sound(s);
    end_config();

    struct Case {
        const char* name;
        void (*fn)();
    };
    const Case cases[] = {
        {"a fresh path can restart a full queue", &full_queue_restarts},
        {"aliases and variants share or keep their pictures", &aliases_and_variants},
        {"temporary failures are tried again, permanent ones are not", &temporary_failures},
        {"a delayed lookup cannot return a retired upload and retries back off", &upload_race_and_backoff},
        {"malformed dimensions stay failed", &malformed},
        {"paths past the remembered ones are still looked up", &paths_past_the_remembered_ones},
        {"the share keeps handed-out pictures and reuses the rest", &the_share},
        {"handed-out handles stay for the session", &handed_out_handles_stay},
    };
    if (argc == 2) {
        const std::string_view mode = argv[1];
        std::printf("game_art_cache_test: %s\n", argv[1]);
        if (mode == "cancel" || mode == "retire" || mode == "exit") cancellation(mode);
        else if (mode == "exit-bundle" || mode == "exit-texture") exit_during_probe(mode == "exit-bundle");
        else if (mode == "bundle") temporary_bundle_failure();
        else if (mode == "delayed") delayed_bundle();
        else if (mode == "truncated") malformed_bundle();
        else if (mode == "keys") extra_bundle_keys();
        else if (mode == "pressure") shared_pressure();
        else if (mode == "last" || mode == "both") last_slot(mode == "both");
        else if (mode == "publish") retirement_during_lookup();
        else if (mode == "churn") pending_churn();
        else if (mode == "oom") logging_oom();
#ifdef KILN_ART_REAL_REGISTRY
        else if (mode == "residency") residency();
        else if (mode == "resident-pressure") resident_pressure();
        else if (mode == "turnover") turnover();
#endif
        else check(false, "unknown test mode");
    } else {
        for (const Case& c : cases) {
            const int before = g_failures;
            c.fn();
            std::printf("%s  %s\n", g_failures == before ? "ok  " : "FAIL", c.name);
        }
    }
    done = true;
    std::printf("game_art_cache_test: %s (%d failed checks)\n", g_failures ? "FAILED" : "passed", g_failures);
    std::fflush(stdout);
    std::fflush(stderr);
    std::_Exit(g_failures ? 1 : 0);  // game_art's worker is detached: no static destructors under it
}
