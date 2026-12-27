// SPDX-License-Identifier: MIT
// kiln.screen: the service. The effect list is core.cpp, the Vulkan is pass.cpp; this file ties them to kiln.ui's present (kiln_ui.h) and to
// the C table (kiln_screen.h).
//
// The Gate (lane G15): kiln.screen is the binder of the client-owned kind localScreen (schema/registry/localScreen.json;
// ../../core/src/services/client_gate.h): its view fields (playing, ready) and its actions (play, stop) for Kiln.Gate, at the
// client world's turn under the calling mod's owner. The old table below keeps its immediate behaviour and records each call
// with the Gate under its caller (an effect's stop and strength under the effect's owner).
//
// Nothing playing means no demand on kiln.ui, which then doesn't call here at all: its present costs one relaxed load. A few seconds after the
// last effect the copy of the frame is freed as well.
//
// The backdrop (since 0.2.0-dev.32.2): Kiln.Ui asks for it while Kiln's menu or a window that takes input is open (kiln_screen.h "the
// backdrop"); backdrop.cpp keeps who asks and the fade, chain.cpp draws it. While it is asked for or fading out it is demand like an effect.
#include "../owner_retire.h"
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cctype>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <string>

#include "../../core/src/gate_schema.g.h"
#include "../../core/src/services/client_gate.h"
#include "backdrop.h"
#include "core.h"
#include "gate_kind.h"
#include "kiln_api.h"
#include "pass.h"
#include "services/kiln_screen.h"
#include "services/kiln_ui.h"

namespace {

constexpr uint32_t kTransferSrcUsage = 0x1;  // VK_IMAGE_USAGE_TRANSFER_SRC_BIT
// Kiln.Vfx's mirror (ScreenNative.cs) checks the same sizes; effect_info since 1.0.
static_assert(sizeof(KilnScreenEffect) == 100 && sizeof(KilnScreenStatus) == 192 && sizeof(KilnScreenApi) == 80);
static_assert(sizeof(KilnScreenEffectInfo) == 24 && offsetof(KilnScreenApi, effect_info) == 72);
// Kiln.Ui's mirror (UiBackdrop.cs) checks these.
static_assert(sizeof(KilnScreenBackdrop) == 80 && sizeof(KilnScreenBackdropStatus) == 176 && offsetof(KilnScreenApi, backdrop) == 56);
constexpr double kLingerSeconds = 3.0;       // so that a run of flashes doesn't rebuild the copy each time

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnUiApi* g_ui = nullptr;
KilnHandle g_subscription = 0;
kscreen::Mixer g_mixer;
kscreen::Backdrop g_backdrop;
std::atomic<uint32_t> g_shown{KILN_SCREEN_BACKDROP_NONE};  // the backdrop the last present drew
std::mutex g_demand_mu;  // play or a backdrop asked against "nothing is playing, so no more calls": one or the other wins
bool g_enabled = false;
const char* g_reason = "kiln.ui is not ready yet";  // why it is off before the pass says anything
std::atomic<uint64_t> g_plays{0}, g_refused{0};
std::atomic<bool> g_warned_full{false};
double g_last_active = 0;

void logf(int level, const char* fmt, ...) {
    char buf[640];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n > 0) g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(std::min<int>(n, sizeof buf - 1))});
}

void log_text(int level, const char* text) { logf(level, "%s", text); }

kscreen::Pass& pass() {
    static kscreen::Pass p(&log_text);
    return p;
}

double now_seconds() {
    static const double freq = [] {
        LARGE_INTEGER f{};
        QueryPerformanceFrequency(&f);
        return static_cast<double>(f.QuadPart);
    }();
    LARGE_INTEGER c{};
    QueryPerformanceCounter(&c);
    return static_cast<double>(c.QuadPart) / freq;
}

void set_demand(uint32_t n) {
    if (g_ui) g_ui->set_pre_overlay_demand(n);
}

// Render thread: the game's frame, inside its present. False leaves the present exactly as the game asked for it.
bool backdrop_active() { return g_backdrop.active() && !pass().backdrop_off() && !pass().backdrop_stepped_aside(); }

bool KILN_CALL on_present(const KilnUiPreOverlay* p, void** out, void*) {
    const double now = now_seconds();
    g_shown.store(KILN_SCREEN_BACKDROP_NONE, std::memory_order_relaxed);
    if (pass().off()) {
        std::lock_guard<std::mutex> lk(g_demand_mu);
        g_mixer.clear();
        g_backdrop.clear();
        set_demand(0);
        return false;
    }
    const bool backdrop = backdrop_active();
    if (g_mixer.count() == 0 && !backdrop) {
        if (now - g_last_active > kLingerSeconds && pass().release_when_idle()) {
            std::lock_guard<std::mutex> lk(g_demand_mu);
            if (g_mixer.count() == 0 && !backdrop_active()) set_demand(0);
        }
        return false;
    }
    g_last_active = now;
    if (!pass().prepare(*p, backdrop)) return false;
    kscreen::GpuFrame frame{};
    if (g_mixer.count() > 0) g_mixer.compose(now, frame);
    kscreen::BackdropFrame bd;
    if (backdrop) g_backdrop.compose(now, pass().backdrop_ready(), bd);
    if (frame.count == 0 && bd.weight <= 0) return false;
    const bool took = pass().present(*p, frame, bd, out);
    if (took) g_shown.store(pass().drawn_mode(), std::memory_order_relaxed);
    return took;
}

void KILN_CALL on_gone(void* device, void* swapchain, void*) { pass().gone(device, swapchain); }

KilnResult KILN_CALL t_status(KilnScreenStatus* out) {
    if (!out || out->size < sizeof(KilnScreenStatus)) return KILN_ERR_INVALID_ARGUMENT;
    const kscreen::PassStatus s = pass().status();
    out->enabled = g_enabled && !s.off;
    out->ready = s.ready;
    out->transfer = static_cast<uint8_t>(s.transfer);
    out->playing = g_mixer.count();
    out->format = s.format;
    out->width = s.width;
    out->height = s.height;
    out->plays = g_plays.load();
    out->refused = g_refused.load();
    out->frames = s.frames;
    out->skipped = s.skipped;
    out->pipeline_ms = s.pipeline_ms;
    std::snprintf(out->reason, sizeof out->reason, "%s", s.off ? s.reason.c_str() : g_enabled ? "" : g_reason);
    return KILN_OK;
}

namespace cg = kiln::clientgate;
namespace gs = kiln::gate::schema;
cg::Kind& gate_kind();

// one play, for the old table and for the Gate's play action
uint32_t play_effect(KilnOwner owner, const KilnScreenEffect* effect) {
    if (!effect || effect->size < sizeof(KilnScreenEffect) || !g_enabled || !g_ui || pass().off()) {
        g_refused.fetch_add(1);
        return 0;
    }
    uint32_t h;
    {
        std::lock_guard<std::mutex> lk(g_demand_mu);
        if (kiln::retire::gone(owner)) return 0;
        h = g_mixer.play(owner, *effect);
        if (h) set_demand(1);
    }
    if (!h) {
        g_refused.fetch_add(1);
        if (!g_warned_full.exchange(true)) logf(KILN_LOG_WARN, "screen: %u effects are playing, the most it takes: further plays are refused", KILN_SCREEN_MAX_EFFECTS);
        return 0;
    }
    g_plays.fetch_add(1);
    logf(KILN_LOG_INFO, "screen: #%u plays: fade in %.2f s, %s, fade out %.2f s", h, effect->fade_in,
         effect->seconds < 0 ? "until stopped" : "for a set time", effect->fade_out);
    return h;
}

uint32_t KILN_CALL t_play(KilnOwner owner, const KilnScreenEffect* effect) {
    const uint32_t h = play_effect(owner, effect);
    if (h) gate_kind().noted(owner, gs::kLocalScreenActPlay, cg::world_key(), "kiln.screen play", {}, cg::receipt("handle", static_cast<int64_t>(h)));
    else gate_kind().noted(owner, gs::kLocalScreenActPlay, cg::world_key(), "kiln.screen play", {}, {}, KILN_GATE_REFUSED, "gate:refused: off, or 8 effects playing");
    return h;
}
KilnResult KILN_CALL t_stop(uint32_t handle, int32_t immediate) {
    const KilnOwner owner = g_mixer.owner_of(handle);
    if (!g_mixer.stop(handle, immediate != 0)) return KILN_ERR_NOT_FOUND;
    gate_kind().noted(owner, gs::kLocalScreenActStop, cg::world_key(), "kiln.screen stop", {}, cg::receipt("stopped", static_cast<int64_t>(1)));
    return KILN_OK;
}
// a strength that follows a value is set every frame: one record a second
KilnResult KILN_CALL t_set_strength(uint32_t handle, float strength) {
    const KilnOwner owner = g_mixer.owner_of(handle);
    if (!g_mixer.set_strength(handle, strength)) return KILN_ERR_NOT_FOUND;
    gate_kind().noted_coalesced(owner, gs::kLocalScreenActPlay, cg::world_key(), "kiln.screen set_strength");
    return KILN_OK;
}
int32_t KILN_CALL t_is_playing(uint32_t handle) { return g_mixer.playing(handle) ? 1 : 0; }
// the get of play's strength and set_strength (since 1.0); a read: nothing recorded with the Gate
KilnResult KILN_CALL t_effect_info(uint32_t handle, KilnScreenEffectInfo* out) {
    if (!out || out->size < sizeof(KilnScreenEffectInfo)) return KILN_ERR_INVALID_ARGUMENT;
    return g_mixer.info(handle, out) ? KILN_OK : KILN_ERR_NOT_FOUND;
}
uint32_t KILN_CALL t_stop_owner(KilnOwner owner, int32_t immediate) {
    g_backdrop.let_go(owner, immediate != 0);
    const uint32_t n = g_mixer.stop_owner(owner, immediate != 0);
    if (n) gate_kind().noted(owner, gs::kLocalScreenActStop, cg::world_key(), "kiln.screen stop_owner", {}, cg::receipt("stopped", static_cast<int64_t>(n)));
    return n;
}

// ---- the backdrop ----
KilnResult KILN_CALL t_backdrop(KilnOwner owner, const KilnScreenBackdrop* b) {
    if (!b) {
        g_backdrop.let_go(owner, false);  // the fade runs on in on_present while there is demand
        return KILN_OK;
    }
    if (b->size < sizeof(KilnScreenBackdrop) || (b->mode != KILN_SCREEN_BACKDROP_BLUR && b->mode != KILN_SCREEN_BACKDROP_DIM)) return KILN_ERR_INVALID_ARGUMENT;
    if (!g_enabled || !g_ui || pass().off() || pass().backdrop_off() || pass().backdrop_stepped_aside()) return KILN_ERR_UNAVAILABLE;
    std::lock_guard<std::mutex> lk(g_demand_mu);
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (!g_backdrop.ask(owner, *b)) return KILN_ERR_INVALID_ARGUMENT;
    set_demand(1);
    return KILN_OK;
}

KilnResult KILN_CALL t_backdrop_status(KilnScreenBackdropStatus* out) {
    if (!out || out->size < sizeof(KilnScreenBackdropStatus)) return KILN_ERR_INVALID_ARGUMENT;
    const kscreen::PassStatus s = pass().status();
    const uint32_t size = out->size;
    *out = KilnScreenBackdropStatus{};
    out->size = size;
    out->asked = g_backdrop.asked_mode();
    out->shown = g_shown.load(std::memory_order_relaxed);
    out->owners = g_backdrop.owners();
    out->available = g_enabled && !s.off && !s.backdrop_off && !s.stepped_aside ? 1 : 0;
    out->blur = out->available && s.blur ? 1 : 0;
    out->level = g_backdrop.level();
    out->frames = s.backdrop_frames;
    out->width = s.backdrop_width;
    out->height = s.backdrop_height;
    out->gpu_ms = s.backdrop_gpu_ms;
    const char* why = !g_enabled ? g_reason : s.off ? s.reason.c_str() : (s.backdrop_off || s.stepped_aside || !s.blur) ? s.backdrop_reason.c_str() : "";
    std::snprintf(out->reason, sizeof out->reason, "%s", why);
    return KILN_OK;
}

// ---- the Gate's localScreen kind ----
KilnResult KILN_CALL gate_read(void*, uint32_t field, const KilnGateKey&, KilnContentValue* out) {
    switch (field) {
    case 0: *out = cg::vint(g_mixer.count()); return KILN_OK;          // playing
    case 1: *out = cg::vbool(pass().status().ready); return KILN_OK;   // ready
    default: return KILN_ERR_INVALID_ARGUMENT;
    }
}
void gate_play(void*, kiln::gate::actions::Call& c) {
    KilnScreenEffect e{};
    std::string why;
    if (!kscreen::effect_from_args(c.args, &e, &why)) return c.refuse(why);
    const uint32_t h = play_effect(c.w.owner, &e);
    if (!h) return c.refuse(pass().off() || !g_enabled ? "gate:unavailable: kiln.screen is off (kiln.log says why)"
                                                       : "gate:refused: 8 effects are playing, the most kiln.screen takes");
    c.after = cg::vint(h);
    c.applied(cg::receipt("handle", static_cast<int64_t>(h)));
}
void gate_stop(void*, kiln::gate::actions::Call& c) {
    const uint32_t handle = static_cast<uint32_t>(c.args.integer("handle", 0));
    const bool now = c.args.flag("immediate", false);
    if (!handle) return c.applied(cg::receipt("stopped", static_cast<int64_t>(g_mixer.stop_owner(c.w.owner, now))));
    if (g_mixer.owner_of(handle) != c.w.owner) return c.refuse("gate:no_key: no effect #" + std::to_string(handle) + " of the calling mod plays");
    c.applied(cg::receipt("stopped", static_cast<int64_t>(g_mixer.stop(handle, now) ? 1 : 0)));
}
cg::Kind& gate_kind() {
    static cg::Kind k = [] {
        cg::Callbacks cb;
        cb.read = &gate_read;
        return cg::Kind(gs::kLocalScreenRegistry, gs::kLocalScreenFields, gs::kLocalScreenFieldCount, gs::kLocalScreenActions,
                        gs::kLocalScreenActionCount, gs::kLocalScreenKey, KILN_WORLD_CLIENT, gs::kLocalScreenSide, cb,
                        KILN_GATE_KIND_NO_SAVE | KILN_GATE_KIND_READ_ANY_THREAD);
    }();
    return k;
}

const KilnScreenApi kTable = {{sizeof(KilnScreenApi), KILN_SCREEN_VERSION}, &t_status, &t_play, &t_stop, &t_set_strength, &t_is_playing, &t_stop_owner,
                               &t_backdrop, &t_backdrop_status, &t_effect_info};

std::string config_dir() {
    char b[1024];
    size_t n = 0;
    if (g_api->path(KILN_PATH_CONFIG, b, sizeof b, &n) != KILN_OK) return {};
    return std::string(b, n);
}

// kiln/config/screen.json with its white space removed; "" when there is none or it can't be read.
std::string config_text() {
    const std::string dir = config_dir();
    if (dir.empty()) return {};
    try {
        const std::u8string u8(dir.begin(), dir.end());
        std::ifstream f(std::filesystem::path(u8) / "screen.json");
        if (!f) return {};
        std::string text((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
        text.erase(std::remove_if(text.begin(), text.end(), [](unsigned char c) { return std::isspace(c) != 0; }), text.end());
        return text;
    } catch (const std::exception&) {
        return {};
    }
}

// {"enabled": false} switches it off. A file that can't be read leaves it on: the switch has to be said to count.
bool switched_off(const std::string& text) { return text.find("\"enabled\":false") != std::string::npos; }

// {"backdropSmoothing": false} (or 0) turns the backdrop's temporal smoothing off; a number is its time constant in seconds (0.6 when absent).
void apply_smoothing(const std::string& text) {
    const float seconds = kscreen::smooth_seconds_from_config(text);
    pass().set_backdrop_smoothing(seconds);
    if (seconds <= 0) logf(KILN_LOG_INFO, "screen: the backdrop's smoothing is off by kiln/config/screen.json: each frame is blurred on its own");
    else if (seconds != kscreen::kBackdropSmoothSeconds) logf(KILN_LOG_INFO, "screen: the backdrop's smoothing takes %.2f s (kiln/config/screen.json)", seconds);
}

// {"backdropExposure": false} (or 0) turns the blurred backdrop's exposure levelling off (exposure.h).
void apply_exposure(const std::string& text) {
    const bool on = kscreen::exposure_from_config(text);
    pass().set_backdrop_exposure(on);
    if (!on) logf(KILN_LOG_INFO, "screen: the backdrop's exposure levelling is off by kiln/config/screen.json: the blur shows unlevelled");
}

// the Gate (a core without it: kiln.screen works as before and records nothing)
void attach_gate() {
    cg::Kind& k = gate_kind();
    k.table().on(gs::kLocalScreenActPlay, &gate_play, nullptr);
    k.table().on(gs::kLocalScreenActStop, &gate_stop, nullptr);
    const auto* gate = static_cast<const KilnGateInternalApi*>(g_api->service(cg::str(KILN_GATE_INTERNAL_SERVICE), KILN_GATE_INTERNAL_VERSION));
    const auto* acts = static_cast<const KilnGateActionsInternalApi*>(
        g_api->service(cg::str(KILN_GATE_ACTIONS_INTERNAL_SERVICE), KILN_GATE_ACTIONS_INTERNAL_VERSION));
    std::string why;
    if (k.attach(gate, acts, g_owner, &why)) logf(KILN_LOG_INFO, "screen: localScreen is a client-owned kind of the Gate%s%s", why.empty() ? "" : ": ", why.c_str());
    else logf(KILN_LOG_INFO, "screen: not on the Gate (%s)", why.c_str());
}

void on_ready(void*) {
    KilnStr name{KILN_UI_SERVICE, sizeof(KILN_UI_SERVICE) - 1};
    const auto* ui = static_cast<const KilnUiApi*>(g_api->service(name, KILN_UI_VERSION));
    if (!ui || ui->header.size < offsetof(KilnUiApi, add_swapchain_usage) + sizeof(void*)) {
        g_reason = "no kiln.ui with a pre-overlay callback here";
        logf(KILN_LOG_WARN, "screen: %s: screen effects are off", g_reason);
        return;
    }
    if (ui->subscribe_pre_overlay(g_owner, &on_present, &on_gone, nullptr, &g_subscription) != KILN_OK) {
        g_reason = "kiln.ui refused the pre-overlay callback";
        logf(KILN_LOG_WARN, "screen: %s: screen effects are off", g_reason);
        return;
    }
    ui->add_swapchain_usage(kTransferSrcUsage);
    g_ui = ui;
    g_enabled = true;
    attach_gate();
    logf(KILN_LOG_INFO, "screen: ready (it draws over the game's UI at this level, the backdrop behind Kiln's menus too); kiln/config/screen.json "
                        "{\"enabled\": false} turns it off");
}

}  // namespace

// kiln-core reads this when kiln_plugin_main answers unavailable (since 0.2.0-dev.32.17; api.cpp dll_manifest, caps.cpp
// parse_manifest): the sides this DLL serves and every table it publishes, so that on a side it does not serve their rows
// say wrong-side instead of service-missing. Keep "services" in step with the register_service calls below
// (native/core/tests/test-caps.sh checks it).
extern "C" KILN_EXPORT const char* KILN_CALL kiln_service_manifest(void) {
    return "{\"format\":1,\"sides\":[\"client\"],\"services\":[\"" KILN_SCREEN_SERVICE "\"]}";
}

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (api->abi_version != KILN_ABI_VERSION || api->size < offsetof(KilnApi, side) + sizeof(void*)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    kiln::retire::attach(api, owner, [](KilnOwner retired, void*) {
        kiln::retire::mark(retired);
        std::lock_guard lock(g_demand_mu);
        g_backdrop.let_go(retired, true);
        g_mixer.stop_owner(retired, true);
    });
    info->id = KilnStr{KILN_SCREEN_SERVICE, sizeof(KILN_SCREEN_SERVICE) - 1};
    info->version = KilnStr{"1", 1};
    if (api->side() != KILN_SIDE_CLIENT) return KILN_ERR_UNAVAILABLE;  // no picture on a dedicated server
    const std::string config = config_text();
    if (switched_off(config)) {
        logf(KILN_LOG_INFO, "screen: off by kiln/config/screen.json: the swapchain stays as the game asks for it");
        return KILN_ERR_UNAVAILABLE;
    }
    apply_smoothing(config);
    apply_exposure(config);
    info->on_ready = &on_ready;
    return api->register_service(owner, KilnStr{KILN_SCREEN_SERVICE, sizeof(KILN_SCREEN_SERVICE) - 1}, &kTable);
}
