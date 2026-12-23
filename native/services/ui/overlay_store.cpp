// SPDX-License-Identifier: MIT
// gate: binder localRender (the overlay's own images and table images, and the slots of the game's bindless table that
// show them: the client-owned kind localRender, schema/registry/localRender.json; DESIGN 8.1 G15)
// The game side of overlay_store_core.h: every game site from sigdb (feature ui.model_overlay,
// client.d/model-overlay.json), every call and read under SEH, nothing hard-coded.
//  - The pump runs on the game's render thread from the character preview's RecordHook link (frame()): application ->
//    renderer -> render-graph owner -> device -> upload heap -> its size limit, as native_images.cpp walks it. It calls
//    preview/ImageAllocate (the stock target description at Kiln's size, with the mip count; usage
//    ui/image.usage_sampled), ui/ImageUpload and preview/ImageRelease.
//  - ui_frame() (game.cpp's GameUiFrame hook) is the only place that calls render/AllocateBindlessRange and
//    ui/BindImage: the game's bind takes no lock, and its own UI binds on this thread.
// A fault in any game call turns the overlay off for the session (one log line).
#include <windows.h>

#include <atomic>
#include <cstdio>
#include <cstring>
#include <limits>
#include <vector>

#include "character_preview_backend.h"
#include "game_functions/preview.g.h"
#include "game_functions/render.g.h"
#include "game_functions/ui.g.h"
#include "gpu_frames.h"
#include "overlay_store.h"
#include "ui.h"

namespace {
constexpr char kFeature[] = "ui.model_overlay";
constexpr size_t kDescRoom = 0x30;  // kiln-game-value: sigdb preview/image_desc.bytes (checked at ready)
// kiln-game-value: sigdb ui/upload.result_bytes (checked at ready: the game's block must fit, overlay_sigdb_test.py)
constexpr size_t kUploadRoom = 0x80;
// kiln-game-value: kept: the size of the game's bindless table (its shaders declare image2D[32768]); only refuses a range past it (v1-overlay review)
constexpr uint32_t kTableSlots = 32768;
// the first three qwords of Upload's result block: the staging memory, its bytes and the row pitch
struct UploadHead {
    uint8_t* mapped;
    uint64_t bytes, pitch;
};

struct Sites {
    uint32_t app_target_renderer = 0, renderer_graph_owner = 0, owner_device = 0, device_upload_heap = 0, heap_limit = 0;
    uint32_t target_flags = 0, usage = 0, desc_mips = 0;
    kpreview::TargetLayout target;
};
Sites g_s;

// ui.cpp's, set before ready(). A pair of its own here would stay empty: inside namespace kui the names mean these.
using kui::g_api;
using kui::g_owner;
std::atomic<bool> g_on{false};
bool g_ui_frame = false;  // game_install hooked the UI frame (plugin main, before ready)

const KilnGateFunctionsApi* gf_api() noexcept {
    if (const auto* t = kiln::gate::functions::bound()) return t;
    if (g_api && g_api->size >= offsetof(KilnApi, service) + sizeof(g_api->service) && g_api->service)
        return kiln::gate::functions::bind_from(g_api);
    return nullptr;
}

// ---- guarded game memory reads (no C++ objects with destructors in these frames: __try) ----
bool seh_ptr(uintptr_t at, uintptr_t* out) {
    __try {
        *out = *reinterpret_cast<const uintptr_t*>(at);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *out = 0;
        return false;
    }
}
bool seh_copy(void* dst, const void* src, size_t n) {
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool call_upload(uintptr_t owner, const knimg::ImageRef* ref, knimg::Mapped* out) {
    // Upload stores a whole result block through its first argument (native_images.cpp, kiln#184), not just the three
    // qwords read here.
    alignas(16) uint8_t result[kUploadRoom] = {};
    UploadHead head{};
    alignas(8) uint64_t access = 0x400;  // the game's own callers' access
    const auto res = kiln::gate::functions::ui::imageUpload::call(gf_api(), g_owner, result,
                                                                  reinterpret_cast<void*>(owner), ref, 7, &access);
    if (!res.ok()) return false;
    std::memcpy(&head, result, sizeof head);
    out->data = head.mapped;
    out->bytes = head.bytes;
    out->pitch = head.pitch;
    return true;
}

// The game, as the core calls it.
struct GameEngine final : kui::ovstore::Engine {
    bool clock(uint64_t* next, uint64_t* completed) override {
        KilnRenderGpuFrames f{};
        f.size = sizeof f;
        if (kui::gpu_frames::query(&f) != KILN_OK || !f.available) return false;
        *next = f.next;
        *completed = f.completed;
        return true;
    }
    bool decode(const void* png, size_t size, std::vector<uint8_t>* rgba, uint32_t* w, uint32_t* h) override {
        return kui::image_decode_png(png, size, rgba, w, h);
    }
    knimg::Call allocate(uintptr_t owner, uint32_t width, uint32_t height, uint32_t mips, uint32_t format,
                         knimg::ImageRef* out) override {
        *out = {};
        alignas(8) uint8_t d[kDescRoom];
        kpreview::fill_target_description(d, sizeof d, g_s.target, width, height, 1, g_s.target_flags, 1,
                                          static_cast<uint8_t>(format), static_cast<uint16_t>(g_s.usage));
        d[g_s.desc_mips] = static_cast<uint8_t>(mips);
        alignas(16) uint8_t scratch[16] = {};
        const auto res = kiln::gate::functions::preview::imageAllocate::call(gf_api(), g_owner, scratch,
                                                                             reinterpret_cast<void*>(owner), d);
        if (!res.ok()) return knimg::Call::faulted;
        if (res.value && !seh_copy(out, res.value, sizeof *out)) return *out = {}, knimg::Call::faulted;
        return out->lo ? knimg::Call::ok : knimg::Call::failed;
    }
    knimg::Call upload(uintptr_t owner, const knimg::ImageRef& ref, knimg::Mapped* out) override {
        *out = {};
        return call_upload(owner, &ref, out) ? knimg::Call::ok : knimg::Call::faulted;
    }
    knimg::Call release(uintptr_t owner, knimg::ImageRef* ref) override {
        return kiln::gate::functions::preview::imageRelease::call(gf_api(), g_owner, reinterpret_cast<void*>(owner), ref)
                       .ok()
                   ? knimg::Call::ok
                   : knimg::Call::faulted;
    }
    knimg::Call range(uintptr_t device, uint32_t count, uint32_t* base, uint32_t* got) override {
        *base = *got = 0;
        const auto res = kiln::gate::functions::render::allocateBindlessRange::call(
            gf_api(), g_owner, reinterpret_cast<void*>(device), 0, count);
        if (!res.ok()) return knimg::Call::faulted;
        const auto first = static_cast<uint32_t>(res.value);
        const auto n = static_cast<uint32_t>(res.value >> 32);
        if (!n) return knimg::Call::ok;
        if (n > count || first >= kTableSlots || kTableSlots - first < n) return knimg::Call::faulted;
        *base = first;
        *got = n;
        return knimg::Call::ok;
    }
    knimg::Call bind(uintptr_t owner, uint32_t slot, const knimg::ImageRef& ref) override {
        return kiln::gate::functions::ui::bindImage::call(gf_api(), g_owner, reinterpret_cast<void*>(owner), slot, &ref)
                       .ok()
                   ? knimg::Call::ok
                   : knimg::Call::faulted;
    }
    void log(int level, const char* text) override {
        if (g_api && g_api->log) g_api->log(g_owner, level, KilnStr{text, std::strlen(text)});
    }
};
GameEngine g_engine;
kui::ovstore::Core g_core(g_engine);

void check_fault() {
    char why[160];
    if (!g_core.take_fault(why)) return;
    g_on.store(false, std::memory_order_release);
    char line[224];
    std::snprintf(line, sizeof line, "ui: character overlay: %s", why);
    g_engine.log(KILN_LOG_WARN, line);
}

bool cst(const char* name, uint32_t* out, char (&why)[160]) {
    int64_t v = 0;
    if (g_api->constant && g_api->constant(KilnStr{name, std::strlen(name)}, &v) == KILN_OK && v >= 0 &&
        static_cast<uint64_t>(v) <= std::numeric_limits<uint32_t>::max()) {
        *out = static_cast<uint32_t>(v);
        return true;
    }
    std::snprintf(why, sizeof why, "%s did not resolve", name);
    return false;
}

// Every game site and the stock target description's layout; false: `why` names the first missing one.
bool resolve(char (&why)[160]) {
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* api = gf_api();
    Sites& s = g_s;
    const auto need_fn = [&](bool ok, const char* name) {
        if (ok) return true;
        std::snprintf(why, sizeof why, "%s did not resolve", name);
        return false;
    };
    if (!need_fn(gf::preview::imageAllocate::is_resolved(api), gf::preview::imageAllocate::kSymbol) ||
        !need_fn(gf::preview::imageRelease::is_resolved(api), gf::preview::imageRelease::kSymbol) ||
        !need_fn(gf::ui::imageUpload::is_resolved(api), gf::ui::imageUpload::kSymbol) ||
        !need_fn(gf::ui::bindImage::is_resolved(api), gf::ui::bindImage::kSymbol) ||
        !need_fn(gf::render::allocateBindlessRange::is_resolved(api), gf::render::allocateBindlessRange::kSymbol))
        return false;
    const struct {
        const char* name;
        uint32_t* to;
    } constants[] = {{"preview/app.target_renderer", &s.app_target_renderer},
                     {"render/renderer.graph_owner", &s.renderer_graph_owner},
                     {"preview/owner.device", &s.owner_device},
                     {"render/device.upload_heap", &s.device_upload_heap},
                     {"render/heap.limit", &s.heap_limit},
                     {"preview/target.desc_flags", &s.target_flags},
                     {"ui/image.usage_sampled", &s.usage},
                     {"preview/image_desc.mips", &s.desc_mips}};
    for (const auto& n : constants)
        if (!cst(n.name, n.to, why)) return false;
    if (s.usage > 0xffff) return std::snprintf(why, sizeof why, "the image usage is out of range"), false;
    uint32_t desc_bytes = 0;
    if (!cst("preview/image_desc.bytes", &desc_bytes, why)) return false;
    if (desc_bytes > kDescRoom || s.desc_mips >= desc_bytes)
        return std::snprintf(why, sizeof why, "the image description does not fit Kiln's room"), false;
    uint32_t result_bytes = 0;
    char unresolved[160] = "";
    const bool have_result = cst("ui/upload.result_bytes", &result_bytes, unresolved);
    if (!knimg::upload_room_fits(have_result, result_bytes, kUploadRoom, why)) return false;  // Upload is never called
    kpreview::TargetSlots ts;
    if (!cst("preview/target.desc", &ts.desc, why) || !cst("preview/target.width", &ts.width, why) ||
        !cst("preview/target.height", &ts.height, why) || !cst("preview/target.depth", &ts.depth, why) ||
        !cst("preview/target.flags_at", &ts.flags, why) || !cst("preview/target.kind", &ts.kind, why) ||
        !cst("preview/target.format", &ts.format, why) || !cst("preview/target.usage_at", &ts.usage, why) ||
        !cst("preview/target.zero_q0", &ts.zero_q0, why) || !cst("preview/target.zero_q1", &ts.zero_q1, why) ||
        !cst("preview/target.zero_d", &ts.zero_d, why) || !cst("preview/target.zero_b0", &ts.zero_b0, why) ||
        !cst("preview/target.zero_b1", &ts.zero_b1, why))
        return false;
    size_t extent = 0;
    if (!kpreview::resolve_target_layout(ts, kDescRoom, &s.target, &extent))
        return std::snprintf(why, sizeof why, "the stock target description's layout does not fit"), false;
    return true;
}
}  // namespace

namespace kui::overlay_store {

ovstore::Core& core() { return g_core; }

bool busy() { return g_on.load(std::memory_order_relaxed) && g_core.busy(); }

void ui_frame_linked(bool linked) { g_ui_frame = linked; }

void frame(uintptr_t app) {
    if (!busy()) return;
    ovstore::Frame f;
    f.now_ms = GetTickCount64();
    uintptr_t renderer = 0, owner = 0, device = 0, heap = 0;
    // a read that faults or finds nothing is no frame for the overlay (the device is being made or goes away)
    if (seh_ptr(app + g_s.app_target_renderer, &renderer) && renderer && seh_ptr(renderer + g_s.renderer_graph_owner, &owner) &&
        owner && seh_ptr(owner + g_s.owner_device, &device) && device && seh_ptr(device + g_s.device_upload_heap, &heap) && heap) {
        f.owner = owner;
        f.device = device;
        uintptr_t limit = 0;
        if (seh_ptr(heap + g_s.heap_limit, &limit)) f.heap_limit = limit;
    }
    g_core.pump(f);
    check_fault();
}

void ui_frame() {
    if (!busy()) return;
    g_core.ui_frame();
    check_fault();
}

void ready(const KilnApi* api, KilnOwner) {
    if (!api) return;
    const bool is_client = !(api->size >= offsetof(KilnApi, side) + sizeof(api->side) && api->side) || api->side() == KILN_SIDE_CLIENT;
    char why[160] = "";
    bool on = false;
    if (!is_client) {
        std::snprintf(why, sizeof why, "character overlays are the game client's");
    } else if (!api->feature || !api->feature(KilnStr{kFeature, sizeof kFeature - 1})) {
        std::snprintf(why, sizeof why, "%s is off on this game build (its capability row says why)", kFeature);
    } else if (!api->feature(KilnStr{"render.gpu_frames", 17})) {
        std::snprintf(why, sizeof why, "the GPU frame clock (render.gpu_frames) is off on this game build");
    } else if (char miss[160] = ""; !resolve(miss)) {
        std::snprintf(why, sizeof why, "%s", miss);
    } else if (!g_ui_frame) {
        std::snprintf(why, sizeof why, "the game's UI frame is not hooked, and overlay images are bound in it");
    } else if (char link[160] = ""; !kui::preview_frame_link(link)) {
        std::snprintf(why, sizeof why, "the character preview's frame link is not in: %s", link);
    } else {
        on = true;
    }
    g_core.set_available(on, why);
    g_on.store(on, std::memory_order_release);
    if (on) return;
    char line[224];
    std::snprintf(line, sizeof line, "ui: character overlays are off: %s", why);
    g_engine.log(is_client ? KILN_LOG_WARN : KILN_LOG_DEBUG, line);
}

}  // namespace kui::overlay_store
