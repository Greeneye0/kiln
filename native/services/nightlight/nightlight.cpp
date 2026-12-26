// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.nightlight writes the light, exposure and fog blocks of the picture this client is drawing: the
// client-owned kind localRender, schema/registry/localRender.json; nothing of it reaches the server or another player)
// gate: raw-function checked kiln.hooks mid links and sigdb symbol lookups. Each site is inside one of the game's render functions,
// after its stores and before the block is used; a gameFunctions tap cannot name these registers.
// kiln.nightlight (native/core/abi/services/kiln_nightlight.h). What each link does is night.h; this file places the links at the
// first set and gives night.h guarded reads and writes.
// Threads: set and status from any thread. The light, sky and exposure links run on the thread that draws the frame, one after the
// other in one picture; the fog link where the game updates its fog. g_mutex guards the target and the reason and is never held while
// game memory is touched or a link is placed.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>

#include "kiln_api.h"
#include "kiln_hook.hpp"
#include "night.h"
#include "sky.h"
#include "services/kiln_hooks.h"
#include "services/kiln_nightlight.h"

namespace {

// Kiln.Vfx's mirror (NightLightNative.cs) checks the same sizes.
static_assert(sizeof(KilnNightLight) == 24 && sizeof(KilnNightLightStatus) == 216 && sizeof(KilnNightLightApi) == 24);

constexpr uint64_t kWorldPictureMs = 500;  // the fog link acts while pictures of the world are being drawn

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnHooksApi* g_hooks = nullptr;

// written once at load, read by the links after they are placed
knl::Offsets g_off;
bool g_available = false, g_fog_available = false;

std::atomic<bool> g_live{false}, g_fog_live{false};  // every link of a part is placed: its handlers act
std::atomic<bool> g_dead{false}, g_fog_dead{false};  // a fault or a strange value: nothing more is written until the game restarts

std::mutex g_mutex;  // g_ease, g_reason
knl::Ease g_ease;
bool g_held = false;  // under g_mutex. A neutral hold still asks for the eye readings.
std::atomic<bool> g_active{false};  // a hold or its last fade out
std::atomic<uint64_t> g_session{0};
const KilnCameraApi* g_camera = nullptr;
const KilnQueriesCellsApi* g_cells = nullptr;
char g_reason[160];

// One sky for this screen, whichever thread draws the next picture. A lock of its own: a sample asks two other services.
std::mutex g_sky_mutex;  // g_sky, g_sky_session
knl::Sky g_sky;
uint64_t g_sky_session = 0;

std::mutex g_place_mutex;  // g_placed, g_fog_placed
size_t g_placed = 0;
bool g_fog_placed = false;

std::atomic<float> g_night{-1}, g_average{0}, g_exposure{0}, g_used{0}, g_black{0};
std::atomic<uint64_t> g_drawn_ms{0};
std::atomic<bool> g_eye_known{false};
std::atomic<float> g_open_sky{-1};
thread_local knl::Frame t_frame;
thread_local uint64_t t_session = 0;

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

void logf(int level, const char* fmt, ...) {
    char buf[400];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n > 0) g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(std::min<int>(n, sizeof buf - 1))});
}

void set_reason(const std::string& why) {
    std::lock_guard lock(g_mutex);
    std::snprintf(g_reason, sizeof g_reason, "%s", why.c_str());
}

double now_seconds() {
    return std::chrono::duration<double>(std::chrono::steady_clock::now().time_since_epoch()).count();
}

knl::Values values_now(uint64_t* session = nullptr) {
    std::lock_guard lock(g_mutex);
    if (session) *session = g_session.load(std::memory_order_relaxed);
    const auto v = g_ease.at(now_seconds());
    if (!g_held && knl::changes_nothing(v)) g_active.store(false, std::memory_order_release);
    return v;
}

// ---- the game's memory: no frame here holds a C++ object with a destructor, as __try requires ----
__declspec(noinline) bool copy(void* to, const void* from, size_t n) {
    __try {
        std::memcpy(to, from, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

struct Guarded {
    bool read(uintptr_t at, void* out, size_t n) { return at >= 0x10000 && copy(out, reinterpret_cast<const void*>(at), n); }
    bool write(uintptr_t at, const void* in, size_t n) { return at >= 0x10000 && copy(reinterpret_cast<void*>(at), in, n); }
};

void fail(knl::Result result, const char* where, std::atomic<bool>& dead) {
    if (result == knl::Result::Ok || dead.exchange(true)) return;
    const std::string why = std::string(where) +
        (result == knl::Result::Fault ? ": a read or a write of the game's memory failed"
                                      : ": the game's memory holds a value that can't be what Kiln read this build to hold") +
        "; off until the game restarts";
    set_reason(why);
    logf(KILN_LOG_ERROR, "night light: %s", why.c_str());
}

// ---- the links ----
bool acting() {
    return g_active.load(std::memory_order_acquire) && g_live.load(std::memory_order_acquire) && !g_dead.load(std::memory_order_relaxed);
}

void KILN_CALL on_light_done(KilnRegisters* r, void*) {
    if (!acting()) return;
    Guarded memory;
    float night = -1;
    uint64_t session = 0;
    const auto values = values_now(&session);
    if (!acting() || session != g_session.load(std::memory_order_acquire)) return;
    const knl::Result result = knl::on_light(memory, r->rdi, g_off, values, &t_frame, &night);
    if (result != knl::Result::Ok) {
        t_frame = knl::Frame{};
        fail(result, "the moon light", g_dead);
        return;
    }
    t_session = session;
    const bool by_sky = night > 0 && values.by_sky > 0;
    float open = -1;
    uint64_t now = 0;
    {
        std::lock_guard lock(g_sky_mutex);
        now = GetTickCount64();  // under the lock, so that it never runs backwards for g_sky
        if (session != g_sky_session || !by_sky) {
            g_sky_session = session;
            g_sky = {};
        }
        if (by_sky) open = g_sky.sample(g_camera, g_cells, g_owner, now);
    }
    t_frame.open_sky = open;
    t_frame.v.eye_limit = knl::limit_for(values, open);
    g_open_sky.store(open, std::memory_order_relaxed);
    g_night.store(night, std::memory_order_relaxed);
    g_drawn_ms.store(now, std::memory_order_release);
}

// A picture can be left unfinished when the last hold is released. Do not apply any
// remaining sky or eye work from that picture to a later, unrelated hold.
bool current_picture() { return acting() && t_session == g_session.load(std::memory_order_acquire); }

void KILN_CALL on_sky_done(KilnRegisters* r, void*) {
    if (!current_picture()) return;
    Guarded memory;
    fail(knl::on_sky(memory, r->rdx, g_off, &t_frame), "the sky light", g_dead);
}

void KILN_CALL on_eye_histogram(KilnRegisters* r, void*) {
    if (!current_picture()) return;
    Guarded memory;
    float black = -1;
    fail(knl::on_eye_histogram(memory, r->rdi, g_off, t_frame, &black), "the automatic exposure's histogram", g_dead);
    if (black >= 0) g_black.store(black, std::memory_order_relaxed);
}

void KILN_CALL on_eye_done(KilnRegisters* r, void*) {
    if (!current_picture()) return;
    Guarded memory;
    knl::EyeSeen seen;
    fail(knl::on_eye_done(memory, r->rdi, g_off, &t_frame, &seen), "the automatic exposure", g_dead);
    if (!seen.known) return;
    g_average.store(seen.average, std::memory_order_relaxed);
    g_exposure.store(seen.exposure, std::memory_order_relaxed);
    g_used.store(seen.used, std::memory_order_relaxed);
    g_eye_known.store(true, std::memory_order_release);
}

void KILN_CALL on_fog_glow(KilnRegisters* r, void*) {
    if (!acting() || !g_fog_live.load(std::memory_order_acquire) || g_fog_dead.load(std::memory_order_relaxed))
        return;
    const uint64_t drawn = g_drawn_ms.load(std::memory_order_acquire);
    if (!drawn || GetTickCount64() - drawn > kWorldPictureMs) return;  // a menu keeps its fog
    Guarded memory;
    fail(knl::on_fog_glow(memory, r->r14, g_off, g_night.load(std::memory_order_relaxed), values_now().fog_glow), "the fog's glow",
         g_fog_dead);
}

// ---- placing ----
struct Site {
    const char* symbol;
    const char* label;
    KilnMidFn fn;
};
constexpr Site kSites[] = {
    {"night/client.LightDone", "nightlight/LightDone", on_light_done},
    {"night/client.SkyLightDone", "nightlight/SkyLightDone", on_sky_done},
    {"night/client.EyeHistogram", "nightlight/EyeHistogram", on_eye_histogram},
    {"night/client.EyeDone", "nightlight/EyeDone", on_eye_done},
};
constexpr Site kFogSite = {"night/client.FogGlowStored", "nightlight/FogGlowStored", on_fog_glow};

enum class Placed { Yes, Later, Never };

Placed place(const Site& site, std::string* why) {
    uintptr_t at = 0;
    if (g_api->symbol(ks(site.symbol), &at) != KILN_OK || !at) {
        *why = std::string(site.symbol) + " did not resolve on this game build";
        return Placed::Never;
    }
    KilnHookOrder order{};
    order.size = sizeof order;
    order.label = ks(site.label);
    KilnHandle handle = 0;
    uint32_t unchecked = 0;
    const KilnResult rc = g_hooks->mid2_checked(g_owner, at, &order, site.fn, nullptr, &handle, &unchecked);
    if (rc == KILN_HOOKS_ERR_UNCHECKED) return Placed::Later;  // a thread could not be checked: the next set tries again
    if (rc != KILN_OK) {
        *why = std::string(site.symbol) + " could not be hooked (" + std::to_string(rc) + "; see kiln.log)";
        return Placed::Never;
    }
    return Placed::Yes;
}

// The links that are not in yet. The levers act only once all of theirs are in; the fog glow has one of its own.
void place_links() {
    std::lock_guard lock(g_place_mutex);
    std::string why;
    while (g_placed < std::size(kSites)) {
        const Placed p = place(kSites[g_placed], &why);
        if (p == Placed::Later) return;
        if (p == Placed::Never) {
            if (!g_dead.exchange(true)) {
                set_reason(why + "; off until the game restarts");
                logf(KILN_LOG_ERROR, "night light: %s; off until the game restarts", why.c_str());
            }
            return;
        }
        ++g_placed;
    }
    if (!g_live.load(std::memory_order_acquire)) {
        // All service DLLs have loaded by the first hold. Publish the immutable tables with g_live.
        const auto* camera = static_cast<const KilnCameraApi*>(g_api->service(ks(KILN_CAMERA_SERVICE), KILN_CAMERA_VERSION));
        const auto* cells = static_cast<const KilnQueriesCellsApi*>(g_api->service(ks(KILN_QUERIES_CELLS_SERVICE), KILN_QUERIES_CELLS_VERSION));
        if (camera && camera->header.size >= offsetof(KilnCameraApi, get_visual) + sizeof(void*) && camera->get_visual &&
            cells && cells->header.size >= offsetof(KilnQueriesCellsApi, cast) + sizeof(void*) && cells->cast) {
            g_camera = camera;
            g_cells = cells;
        }
        g_live.store(true, std::memory_order_release);
        logf(KILN_LOG_INFO, "night light: hooked the moon light, the sky light and the automatic exposure");
    }
    if (!g_fog_available || g_fog_placed || g_fog_dead.load(std::memory_order_relaxed)) return;
    const Placed p = place(kFogSite, &why);
    if (p == Placed::Yes) {
        g_fog_placed = true;
        g_fog_live.store(true, std::memory_order_release);
    } else if (p == Placed::Never && !g_fog_dead.exchange(true)) {
        set_reason("the fog glow: " + why);
        logf(KILN_LOG_WARN, "night light: the fog keeps its glow: %s", why.c_str());
    }
}

// ---- the table ----
KilnResult KILN_CALL nl_set(const KilnNightLight* values, float fade_seconds) {
    knl::Values next;  // the game's own night
    if (values && (values->size < sizeof(KilnNightLight) ||
                   !knl::target(values->moon, values->sky, values->ambient, values->fog_glow, values->eye_limit, &next)))
        return KILN_ERR_INVALID_ARGUMENT;
    if (!g_available || g_dead.load(std::memory_order_relaxed)) return KILN_ERR_UNAVAILABLE;
    const double seconds = std::isfinite(fade_seconds) ? std::clamp(fade_seconds, 0.0f, 3600.0f) : 0.0f;
    {
        std::lock_guard lock(g_mutex);
        const double now = now_seconds();
        const bool beginning = values && !g_held && knl::changes_nothing(g_ease.at(now));
        g_ease.set(next, now, seconds);
        g_held = values != nullptr;
        if (beginning) {
            g_session.fetch_add(1, std::memory_order_release);
            g_drawn_ms.store(0, std::memory_order_release);
            g_open_sky.store(-1, std::memory_order_relaxed);
            g_night.store(-1, std::memory_order_relaxed);
            g_black.store(0, std::memory_order_relaxed);
            g_eye_known.store(false, std::memory_order_relaxed);
        }
        g_active.store(g_held || !knl::changes_nothing(g_ease.at(now)), std::memory_order_release);
    }
    if (values) place_links();  // nothing is hooked for a player nobody has darkened
    return g_dead.load(std::memory_order_relaxed) ? KILN_ERR_UNAVAILABLE : KILN_OK;
}

KilnResult KILN_CALL nl_status(KilnNightLightStatus* out) {
    if (!out || out->size < sizeof(KilnNightLightStatus)) return KILN_ERR_INVALID_ARGUMENT;
    KilnNightLightStatus s{};
    s.size = out->size;
    s.available = g_available && !g_dead.load(std::memory_order_relaxed);
    s.fog_available = s.available && g_fog_available && !g_fog_dead.load(std::memory_order_relaxed);
    s.hooked = g_live.load(std::memory_order_acquire);
    // Reading the fade first lets a completed release clear g_active.
    knl::Values v = s.available && s.hooked ? values_now() : knl::Values{};
    const uint64_t drawn = g_drawn_ms.load(std::memory_order_acquire);
    s.drawing = s.available && acting() && drawn && GetTickCount64() - drawn <= 1000;
    if (!s.fog_available || !g_fog_live.load(std::memory_order_acquire)) v.fog_glow = 1;
    s.moon = v.moon;
    s.sky = v.sky;
    s.ambient = v.ambient;
    s.fog_glow = v.fog_glow;
    const float open = s.drawing && v.by_sky > 0 ? g_open_sky.load(std::memory_order_relaxed) : -1;
    s.eye_limit = knl::limit_for(v, open);
    s.eye_share = v.eye_share;
    s.night = g_night.load(std::memory_order_relaxed);
    if (s.drawing && s.night > 0 && v.eye_share > 0) {
        s.reserved[0] = v.by_sky <= 0 ? KILN_NIGHT_LIMIT_MOD : open >= 0 ? KILN_NIGHT_LIMIT_SKY : KILN_NIGHT_LIMIT_DEFAULT;
        if (open >= 0) s.reserved[1] = static_cast<uint8_t>(std::lround(open * 100));
    }
    if (g_eye_known.load(std::memory_order_acquire)) {
        s.eye_known = 1;
        s.eye_brightness = g_average.load(std::memory_order_relaxed);
        s.eye_exposure = g_exposure.load(std::memory_order_relaxed);
        s.eye_used = g_used.load(std::memory_order_relaxed);
        s.eye_black = g_black.load(std::memory_order_relaxed);
    }
    {
        std::lock_guard lock(g_mutex);
        std::memcpy(s.reason, g_reason, sizeof s.reason);
    }
    *out = s;
    return KILN_OK;
}

const KilnNightLightApi kTable = {{sizeof(KilnNightLightApi), KILN_NIGHTLIGHT_VERSION}, &nl_set, &nl_status};

// ---- load ----
bool constant(const char* name, uint32_t* out) {
    int64_t v = 0;
    if (g_api->constant(ks(name), &v) != KILN_OK || v < 0 || v > 0xffff) return false;
    *out = static_cast<uint32_t>(v);
    return true;
}

// Why a part is off (empty: on). The qualified feature holds the constants to the values Kiln read on this exact build.
std::string part(const char* feature, bool offsets) {
    const std::string name = std::string("qualified/") + feature;
    if (!g_hooks) return "kiln.hooks has no checked installation here";
    if (g_api->feature(ks(name.c_str())))
        return offsets ? std::string() : std::string("the offsets of ") + feature + " are not ones Kiln can use";
    if (g_api->feature(ks(feature))) return std::string("Kiln has not read the night light on this game build (") + feature + ")";
    return std::string("the night light's places were not found in this game build, or hooks are off (") + feature + ")";
}

void load() {
    const KilnHooksApi* h = kiln::hooks_v2(g_api);
    g_hooks = h && h->header.size >= offsetof(KilnHooksApi, mid2_checked) + sizeof(void*) && h->mid2_checked ? h : nullptr;
    knl::Offsets& o = g_off;
    const bool levers = constant("night/light.active", &o.light_active) && constant("night/light.clouds", &o.light_clouds) &&
                        constant("night/light.moon", &o.light_moon) && constant("night/light.sun_fade", &o.light_sun_fade) &&
                        constant("night/light.moon_fade", &o.light_moon_fade) && constant("night/factors.sky", &o.factors_sky) &&
                        constant("night/eye.bins", &o.eye_bins) && constant("night/eye.average", &o.eye_average) &&
                        constant("night/eye.main", &o.eye_main) && constant("night/eye.second", &o.eye_second) &&
                        constant("night/eye.inverse", &o.eye_inverse) && constant("night/eye.automatic", &o.eye_automatic);
    const bool fog = constant("night/fog.glow", &o.fog_glow);
    const std::string why = part("render.night_light", levers && knl::light_offsets_ok(o));
    const std::string why_fog = part("render.night_fog_glow", fog && knl::fog_offsets_ok(o));
    g_available = why.empty();
    g_fog_available = why_fog.empty();
    if (!g_available) {
        set_reason(why);
        logf(KILN_LOG_WARN, "night light: off on this game build, the game's night stays: %s", why.c_str());
    } else if (!g_fog_available) {
        set_reason("the fog glow: " + why_fog);
        logf(KILN_LOG_WARN, "night light: the fog keeps its glow: %s", why_fog.c_str());
    }
}

}  // namespace

extern "C" KILN_EXPORT const char* KILN_CALL kiln_service_manifest(void) {
    return "{\"format\":1,\"sides\":[\"client\"],\"services\":[\"" KILN_NIGHTLIGHT_SERVICE "\"]}";
}

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (api->abi_version != KILN_ABI_VERSION || api->size < offsetof(KilnApi, side) + sizeof(void*)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    info->id = ks(KILN_NIGHTLIGHT_SERVICE);
    info->version = ks("1");
    if (api->side() != KILN_SIDE_CLIENT) return KILN_ERR_UNAVAILABLE;  // no picture on a dedicated server
    load();
    // registered when off too: status gives the reason
    return api->register_service(owner, KilnStr{KILN_NIGHTLIGHT_SERVICE, sizeof(KILN_NIGHTLIGHT_SERVICE) - 1}, &kTable);
}
