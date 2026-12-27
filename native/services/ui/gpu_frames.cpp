// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.render's GPU frame clock: the game client's graphics device counters, read only, never
// written, hooked or called; the client-owned kind localRender, schema/registry/localRender.json; DESIGN 8.1 G15)
// gate: raw-function resolves non-function vtable address symbol preview/VulkanBackendVtable via api->symbol; no game functions called or hooked
// kiln.render v8's GPU frame clock (0.2.0-dev.32.17, kiln#184; kiln_render.h KilnRenderGpuFrames, docs/kiln/render.md
// "GPU frame clock"). The game's graphics device counts the frame its renderer builds (next), the last one it handed
// to the GPU (submitted) and the last one the GPU finished (completed); BeginFrame waits on that before it reuses a
// frame slot. Kiln reads them; every offset comes from sigdb (render.gpu_frames, client.d/gpu-frames.json):
//   application -> [+ preview/app.target_renderer] renderer -> [+ render/renderer.graph_owner] render-graph owner
//   -> [+ preview/owner.device] device; the device's backend [+ preview/device.backend] has the Vulkan backend's vtable
//   (preview/VulkanBackendVtable); its counters are at render/device.frame_* and frames in flight at
//   render/device.frames_in_flight.
// The application is the one the character preview's RecordFrame entry link sees in rcx (character_preview.cpp calls
// note_application): the clock adds no link of its own, so it is off where that link is not in.
// A sample that finds the device not as measured (another vtable, frames in flight out of range, counters out of
// order) turns the clock off for the session and lowers the row; a moment without a device (before the first frame,
// while it is made or goes away) or a faulting read only answers available 0 for that call.
// A query takes no lock: it loads one published snapshot (on or off, the layout, the reason) and reads from it. Only
// ready() and the one switch-off publish, under g_mu; the switch-off also reports the row, once, from the thread whose
// sample found the device not as measured.
#include <windows.h>

#include <atomic>
#include <cstdio>
#include <cstring>
#include <deque>
#include <mutex>

#include "gpu_frames.h"
#include "gpu_frames_core.h"
#include "services/kiln_caps.h"

namespace {
constexpr char kRow[] = "render.gpu_frames";

// What queries read, published whole and never changed afterwards: whether they sample, the layout sigdb gave (fixed
// while on), and why they answer available 0 when off.
struct Published {
    bool on = false;
    kgpuframes::Layout layout;
    char off[256] = "";
};
const Published kNotReady{false, {}, "the frame clock is not ready yet (kiln.ui has not started)"};

std::atomic<uintptr_t> g_app{0};               // the application RecordFrame last recorded a frame for
std::atomic<const Published*> g_pub{&kNotReady};  // what queries read now (acquire); a new one replaces it whole
std::mutex g_mu;                               // g_r, g_published and the texts behind them; never held across a report or a log
std::deque<Published> g_published;             // every snapshot published (kept: a query may still read an older one;
                                               // ready once and a switch-off once, so a few in a process)
kgpuframes::Readiness g_r;
char g_layout_why[128] = "", g_link_why[160] = "", g_wrong_why[128] = "";

// Under g_mu: a new snapshot, published with release (a query that loads it sees all of it).
void publish_locked(bool on, const kgpuframes::Layout& layout, const char* off) {
    Published& p = g_published.emplace_back();
    p.on = on;
    p.layout = layout;
    kgpuframes::copy_text(p.off, sizeof p.off, off);
    g_pub.store(&p, std::memory_order_release);
}
std::atomic<uint32_t> g_logged{0};  // one log line per kind of failed sample (bit per kgpuframes::Got)
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnCapsApi* g_caps = nullptr;

void log_line(int level, const char* text) {
    if (g_api && g_api->log) g_api->log(g_owner, level, KilnStr{text, std::strlen(text)});
}

// One aligned read of the game's memory, in program order (volatile: the compiler keeps the counters' order).
bool seh_read(uintptr_t at, void* to, size_t bytes) {
    __try {
        if (bytes == 8) {
            const uint64_t v = *reinterpret_cast<const volatile uint64_t*>(at);
            std::memcpy(to, &v, 8);
        } else if (bytes == 4) {
            const uint32_t v = *reinterpret_cast<const volatile uint32_t*>(at);
            std::memcpy(to, &v, 4);
        } else {
            return false;
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// The row as g_r says now (kiln.ui reports it only when it turns the core's own row off).
void report_row() {
    kgpuframes::CapRow row;
    {
        std::lock_guard lk(g_mu);
        g_r.layout_why = g_layout_why;
        g_r.link_why = g_link_why;
        g_r.wrong_why = g_wrong_why;
        row = kgpuframes::capability_row(g_r);
    }
    if (row.report && g_caps && g_caps->report)
        g_caps->report(g_owner, KilnStr{kRow, sizeof kRow - 1}, row.state, row.reason, KilnStr{row.text, std::strlen(row.text)});
}

bool sym(const char* name, uintptr_t* out) {
    return g_api->symbol && g_api->symbol(KilnStr{name, std::strlen(name)}, out) == KILN_OK && *out;
}
bool cst(const char* name, int64_t* out) {
    return g_api->constant && g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK;
}

// render.gpu_frames' names into a layout; false: `why` names the first one that did not come.
bool resolve(kgpuframes::Layout* L, char (&why)[128]) {
    struct Constant {
        const char* name;
        int64_t* to;
    };
    const Constant constants[] = {
        {"preview/app.target_renderer", &L->app_target_renderer}, {"render/renderer.graph_owner", &L->renderer_graph_owner},
        {"preview/owner.device", &L->owner_device},               {"preview/device.backend", &L->device_backend},
        {"render/device.frame_next", &L->frame_next},             {"render/device.frame_submitted", &L->frame_submitted},
        {"render/device.frame_completed", &L->frame_completed},   {"render/device.frames_in_flight", &L->frames_in_flight},
    };
    for (const Constant& c : constants)
        if (!cst(c.name, c.to)) {
            std::snprintf(why, sizeof why, "%s did not resolve", c.name);
            return false;
        }
    if (!sym("preview/VulkanBackendVtable", &L->vulkan_vtable)) {
        std::snprintf(why, sizeof why, "preview/VulkanBackendVtable did not resolve");
        return false;
    }
    return kgpuframes::check(*L, why);
}

// A sample said the device is not as measured: off for the session, the row lowered, one log line.
void turn_off(kgpuframes::Got got) {
    bool first = false;
    {
        std::lock_guard lk(g_mu);
        if (!g_r.layout_wrong) {
            first = true;
            g_r.layout_wrong = true;
            kgpuframes::copy_text(g_wrong_why, sizeof g_wrong_why, kgpuframes::text_of(got));
            publish_locked(false, g_pub.load(std::memory_order_relaxed)->layout, g_wrong_why);
        }
    }
    if (!first) return;
    char line[256];
    std::snprintf(line, sizeof line, "render: the GPU frame clock is off for this session: %s", kgpuframes::text_of(got));
    log_line(KILN_LOG_WARN, line);
    report_row();
}
}  // namespace

namespace kui::gpu_frames {

void note_application(uintptr_t app) {
    if (app && g_app.load(std::memory_order_relaxed) != app) g_app.store(app, std::memory_order_release);
}

bool recording(uintptr_t& app, uintptr_t& graph, uintptr_t& graphics, KilnRenderGpuFrames& counters) {
    const auto* now = g_pub.load(std::memory_order_acquire);
    app = g_app.load(std::memory_order_acquire);
    return now->on && kgpuframes::sample(now->layout, app, seh_read, &counters, &graph, &graphics) == kgpuframes::Got::ok &&
           counters.next > counters.submitted;
}

bool photo_clock(uintptr_t graph, uintptr_t graphics, uint64_t& submitted) {
    const auto* now = g_pub.load(std::memory_order_acquire);
    uintptr_t g{}, d{};
    KilnRenderGpuFrames clock{};
    if (!now->on || kgpuframes::sample(now->layout, g_app.load(std::memory_order_acquire), seh_read,
                                      &clock, &g, &d) != kgpuframes::Got::ok || graph != g || graphics != d)
        return false;
    submitted = clock.submitted;
    return true;
}

KilnResult KILN_CALL query(KilnRenderGpuFrames* out) {
    if (!out || out->size < sizeof(KilnRenderGpuFrames)) return KILN_ERR_INVALID_ARGUMENT;
    const Published* now = g_pub.load(std::memory_order_acquire);  // no lock: a snapshot nobody changes
    if (!now->on) {
        kgpuframes::unavailable(out, now->off);
        return KILN_OK;
    }
    const auto got = kgpuframes::sample(now->layout, g_app.load(std::memory_order_acquire), seh_read, out);
    if (got == kgpuframes::Got::ok || got == kgpuframes::Got::no_application || got == kgpuframes::Got::no_device) return KILN_OK;
    if (kgpuframes::layout_wrong(got)) {
        turn_off(got);
    } else if (!(g_logged.fetch_or(1u << static_cast<uint32_t>(got)) & (1u << static_cast<uint32_t>(got)))) {
        char line[256];
        std::snprintf(line, sizeof line, "render: the GPU frame clock answered 'not available': %s", kgpuframes::text_of(got));
        log_line(KILN_LOG_INFO, line);
    }
    return KILN_OK;
}

void ready(const KilnApi* api, KilnOwner owner) {
    if (!api) return;
    const auto* caps = api->service
                           ? static_cast<const KilnCapsApi*>(api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, 1))
                           : nullptr;
    g_api = api;
    g_owner = owner;
    g_caps = caps && caps->header.size >= offsetof(KilnCapsApi, report) + sizeof(caps->report) ? caps : nullptr;
    const bool client = !(api->size >= offsetof(KilnApi, side) + sizeof(api->side) && api->side) || api->side() == KILN_SIDE_CLIENT;
    const bool feature = client && api->feature && api->feature(KilnStr{kRow, sizeof kRow - 1});
    kgpuframes::Layout layout;
    char layout_why[128] = "";
    const bool checked = feature && resolve(&layout, layout_why);
    char link_why[160] = "";
    const bool link = checked && kui::preview_frame_link(link_why);
    {
        std::lock_guard lk(g_mu);
        g_r = {};
        g_r.client = client;
        g_r.feature = feature;
        g_r.layout = checked;
        g_r.frame_link = link;
        kgpuframes::copy_text(g_layout_why, sizeof g_layout_why, layout_why);
        kgpuframes::copy_text(g_link_why, sizeof g_link_why, link_why);
        g_wrong_why[0] = 0;
        char off[256] = "";
        if (!client) std::snprintf(off, sizeof off, "%s", kgpuframes::kServerText);
        else if (!feature) std::snprintf(off, sizeof off, "render.gpu_frames is off on this game build (its capability row says why)");
        else if (!checked) std::snprintf(off, sizeof off, "the frame clock's layout: %s", layout_why);
        else if (!link) std::snprintf(off, sizeof off, "the character preview's frame link is not in: %s", link_why);
        const bool on = client && feature && checked && link;
        publish_locked(on, on ? layout : kgpuframes::Layout{}, off);
    }
    if (client && feature && !(checked && link)) {
        char line[256];
        std::snprintf(line, sizeof line, "render: the GPU frame clock is off: %s",
                      !checked ? layout_why : link_why);
        log_line(KILN_LOG_WARN, line);
    }
    report_row();
}

}  // namespace kui::gpu_frames
