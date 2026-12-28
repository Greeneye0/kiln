// SPDX-License-Identifier: MIT
// gate: binder localRender (reads the game client's own time stamps; writes nothing and calls nothing of the game)
// gate: raw-function resolves the address of the Vulkan backend's table (symbol preview/VulkanBackendVtable), as gpu_frames.cpp does, to tell
// the backend it reads; no game function is called or hooked through it
// The game side of work_time_core.h, for kiln.render's work_read.
//
// Processor time: QueryPerformanceCounter around Kiln's own work in a frame, only while somebody asks.
// Graphics time: the game stamps the start and end of every command list it records. When it uses a frame slot again,
// BeginFrame reads the stamps of the frame before in that slot and has render/FrameStampsReset clear them. Kiln's link
// stands before that function: the graphics card is past the frame, the stamps are still there. Kiln reads them itself,
// with vkGetQueryPoolResults and without waiting: the game's own sum (its dynamic resolution uses it) takes at most 128
// pairs out of the pool and goes on adding beyond its buffer when a frame has more, so it is no measure.
//
// The link goes in with the first question and comes out about two seconds after the last one, at the start of a frame.
// A read that finds something else than sigdb measured turns the graphics part off for the session, with one line in the
// log; Kiln's processor time is still counted then.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <mutex>

#include <vulkan/vulkan.h>

#include "game_functions/render.g.h"
#include "gpu_frames.h"
#include "ui.h"
#include "work_time.h"

namespace kui::work_time {
kwork::Core core;
namespace {
namespace gf = kiln::gate::functions;
constexpr uint32_t kPairs = 256;  // limit: the stamp pairs of one frame Kiln has room for (render/stamps.pairs)

struct Layout {
    uint32_t device_backend = 0, frame_next = 0, frames_in_flight = 0;            // the graphics device
    uint32_t stamp_pool = 0, stamp_pairs = 0, frame_number = 0, pairs = 0;        // its stamps
    uint32_t pool_handle = 0, backend_device = 0, backend_tick = 0;
    uintptr_t vulkan_vtable = 0;
};
Layout L;
std::atomic<const char*> off{"Kiln has not started yet."};  // why there are no graphics numbers; null: they come
std::atomic<bool> stopped{};
std::atomic<uint64_t> generation{};

struct Link {
    std::mutex mu;
    gf::Subscription reset;
    PFN_vkGetQueryPoolResults results = nullptr;  // the reset link's thread only, for `device`
    VkDevice device = VK_NULL_HANDLE;
    uint64_t resolved = 0;
};
Link& link() {
    static auto* l = new Link;  // static destructors must not call into kiln-core at exit
    return *l;
}

template <class T> bool fetch(uintptr_t at, uint32_t offset, T* out) {
    if (!at) return false;
    __try {
        std::memcpy(out, reinterpret_cast<const void*>(at + offset), sizeof *out);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
void turn_off(const char* why) {
    const char* none = nullptr;
    if (off.compare_exchange_strong(none, why))
        logf(KILN_LOG_WARN, "render: the graphics time of a frame is off for this session: %s", why);
}
int64_t ticks() {
    LARGE_INTEGER t;
    QueryPerformanceCounter(&t);
    return t.QuadPart;
}
uint64_t nanoseconds(int64_t span) {
    static const int64_t rate = [] {
        LARGE_INTEGER f;
        QueryPerformanceFrequency(&f);
        return f.QuadPart;
    }();
    return span > 0 && rate > 0 ? static_cast<uint64_t>(static_cast<double>(span) * 1e9 / static_cast<double>(rate)) : 0;
}

// The frame that used slot `slot` last: the newest one before `next`.
uint64_t frame_in(uint32_t slot, uint64_t next, uint32_t in_flight) {
    for (uint64_t back = 1; back <= in_flight && back < next; ++back)
        if ((next - back) % in_flight == slot) return next - back;
    return 0;
}

// Before the game clears the stamps of the frame that used this slot. Never waits, writes nothing.
void on_reset(gf::render::frameStampsReset::BeforeEvent& ev) {
    if (!core.wanted() || off.load(std::memory_order_acquire)) return;
    const auto device = reinterpret_cast<uintptr_t>(ev.device), pool = reinterpret_cast<uintptr_t>(ev.pool);
    uintptr_t backend = 0, vtable = 0, held = 0;
    uint64_t next = 0;
    uint32_t in_flight = 0;
    VkDevice vk = VK_NULL_HANDLE;
    VkQueryPool stamps = VK_NULL_HANDLE;
    float tick = 0;
    if (!fetch(device, L.device_backend, &backend) || !fetch(backend, 0, &vtable) || !fetch(device, L.stamp_pool, &held) ||
        !fetch(device, L.frame_next, &next) || !fetch(device, L.frames_in_flight, &in_flight) ||
        !fetch(backend, L.backend_device, &vk) || !fetch(backend, L.backend_tick, &tick) ||
        !fetch(pool, L.pool_handle, &stamps))
        return turn_off("reading the game's time stamps faulted");
    const uint32_t pairs = ev.count / 2, slot = ev.first / (2 * L.pairs);
    if (vtable != L.vulkan_vtable || held != pool || !vk || !stamps || !(tick > 0) || !std::isfinite(tick) || !in_flight ||
        in_flight > 16 || slot >= in_flight || ev.first % (2 * L.pairs) || ev.count % 2 || !pairs || pairs > L.pairs)
        return turn_off("the game's time stamps are not as Kiln measured them");
    const uint64_t frame = frame_in(slot, next, in_flight);
    auto& l = link();
    const auto current = generation.load(std::memory_order_acquire);
    if (l.device != vk || l.resolved != current) {
        l.results = reinterpret_cast<PFN_vkGetQueryPoolResults>(vk_device_function(vk, "vkGetQueryPoolResults"));
        l.device = vk;
        l.resolved = current;
    }
    if (!l.results) return core.finished(frame, nullptr, pairs, L.pairs);
    struct Value {
        uint64_t at, there;
    } values[2 * kPairs];
    const VkResult rc = l.results(vk, stamps, ev.first, ev.count, sizeof values, values, sizeof *values,
                                  VK_QUERY_RESULT_64_BIT | VK_QUERY_RESULT_WITH_AVAILABILITY_BIT);
    if (rc != VK_SUCCESS && rc != VK_NOT_READY) return core.finished(frame, nullptr, pairs, L.pairs);
    kwork::Stamps read[kPairs];
    for (uint32_t i = 0; i < pairs; ++i) {
        const Value &a = values[2 * i], &b = values[2 * i + 1];
        read[i].there = a.there && b.there && a.at <= b.at;
        if (!read[i].there) continue;
        // The difference first: a tick is less than a nanosecond on some cards and the counts are huge.
        const double ns = static_cast<double>(b.at - a.at) * tick;
        if (ns >= static_cast<double>(INT64_MAX)) read[i].there = false;
        else read[i].end = static_cast<uint64_t>(ns);
    }
    core.finished(frame, read, pairs, L.pairs);
}
void copy(char (&to)[128], const char* text) {
    std::strncpy(to, text, sizeof to - 1);
    to[sizeof to - 1] = 0;
}
}  // namespace

KilnResult KILN_CALL read(KilnHandle view, KilnRenderWork* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    *out = {};
    out->size = size;
    out->gpu_ns = out->view_gpu_ns = -1;
    KilnRenderGpuFrames clock{};
    clock.size = sizeof clock;
    if (gpu_frames::query(&clock) != KILN_OK || !clock.available) return copy(out->detail, clock.detail), KILN_ERR_UNAVAILABLE;
    const char* why = off.load(std::memory_order_acquire);
    kwork::Report r;
    {
        // One lock around the link and the question: frame() takes the link out only while nobody asks.
        auto& l = link();
        std::lock_guard lock(l.mu);
        if (stopped.load(std::memory_order_acquire)) return copy(out->detail, "The game is closing."), KILN_ERR_UNAVAILABLE;
        if (!why && !l.reset) l.reset = gf::render::frameStampsReset::before<&on_reset>(g_owner);
        if (!why && !l.reset) turn_off(why = "the link to the game's time stamps could not be installed");
        r = core.read(GetTickCount64(), view);
    }
    if (!r.frame) return copy(out->detail, "Measuring has begun: ask again in a few frames."), KILN_OK;
    out->state = KILN_WORK_READY;
    out->frame = r.frame;
    if (r.gpu) out->gpu_ns = static_cast<int64_t>(r.gpu_ns);
    out->pictures_ns = static_cast<int64_t>(r.own[static_cast<size_t>(Part::pictures)]);
    out->copies_ns = static_cast<int64_t>(r.own[static_cast<size_t>(Part::copies)]);
    out->meshes_ns = static_cast<int64_t>(r.own[static_cast<size_t>(Part::meshes)]);
    out->views_ns = static_cast<int64_t>(r.own[static_cast<size_t>(Part::views)]);
    out->view_frame = r.view_frame;
    out->pairs = r.pairs, out->view_pairs = r.view_pairs;
    if (r.view_gpu) out->view_gpu_ns = static_cast<int64_t>(r.view_ns);
    if (why) copy(out->detail, why);
    else if (!r.gpu || (r.view_frame && !r.view_gpu))
        copy(out->detail, "The game has not timed all of this frame's graphics work: too many command lists, or a stamp is missing.");
    return KILN_OK;
}

void frame() {
    if (!core.wanted()) return;
    KilnRenderGpuFrames clock{};
    clock.size = sizeof clock;
    const bool known = !stopped.load(std::memory_order_acquire) && gpu_frames::query(&clock) == KILN_OK && clock.available;
    auto& l = link();
    if (known && core.frame(clock.next, GetTickCount64(), !off.load(std::memory_order_acquire))) return;
    if (!known) core.close();
    std::lock_guard lock(l.mu);
    if (!core.wanted()) l.reset.reset();
}

Own::Own(Part part, uint64_t frame) : part_(part), frame_(frame), start_(core.wanted() ? ticks() : 0) {}
Own::~Own() {
    if (start_) core.own(part_, frame_, nanoseconds(ticks() - start_));
}

Drawing::Drawing(uint64_t view, const stages::Frame& f, const void* scope) : view_(view) {
    if (!view || !core.wanted() || off.load(std::memory_order_acquire)) return;
    // scope -> [0] the frame's container -> [0] the graph, [16] the frame object that counts the pairs
    uintptr_t container = 0, graph = 0, object = 0, device = 0;
    uint64_t number = 0;
    uint32_t pairs = 0;
    if (!fetch(reinterpret_cast<uintptr_t>(scope), 0, &container) || !fetch(container, 0, &graph) || graph != f.graph ||
        !fetch(container, 16, &object) || !fetch(object, 0, &device) || device != f.device ||
        !fetch(object, L.frame_number, &number) || number != f.number || !fetch(object, L.stamp_pairs, &pairs) || pairs > L.pairs) {
        turn_off("the frame being recorded does not count time stamps as Kiln measured");
        return;
    }
    frame_object_ = object;
    number_ = number;
    first_ = pairs;
}
Drawing::~Drawing() {
    uint64_t number = 0;
    uint32_t pairs = 0;
    if (frame_object_ && fetch(frame_object_, L.frame_number, &number) && number == number_ &&
        fetch(frame_object_, L.stamp_pairs, &pairs))
        core.drew(view_, number_, first_, pairs);
}

void ready() {
    const auto feature = [](const char* k) { return g_api && g_api->feature && g_api->feature({k, std::strlen(k)}); };
    const auto field = [](const char* k, uint32_t* out, int64_t align) {
        int64_t v = 0;
        if (g_api->constant({k, std::strlen(k)}, &v) != KILN_OK || v <= 0 || v >= (1 << 20) || v % align) return false;
        *out = static_cast<uint32_t>(v);
        return true;
    };
    constexpr char table[] = "preview/VulkanBackendVtable";
    const bool ok = feature("render.work_time") && g_api->constant && g_api->symbol &&
                    field("preview/device.backend", &L.device_backend, 8) && field("render/device.frame_next", &L.frame_next, 8) &&
                    field("render/device.frames_in_flight", &L.frames_in_flight, 4) &&
                    field("render/device.stamp_pool", &L.stamp_pool, 8) && field("render/frame.stamp_pairs", &L.stamp_pairs, 4) &&
                    field("render/frame.number", &L.frame_number, 8) && field("render/stamps.pairs", &L.pairs, 1) &&
                    L.pairs <= kPairs && field("render/stamp_pool.handle", &L.pool_handle, 8) &&
                    field("render/backend.device", &L.backend_device, 8) && field("render/backend.tick", &L.backend_tick, 4) &&
                    g_api->symbol({table, sizeof table - 1}, &L.vulkan_vtable) == KILN_OK && L.vulkan_vtable &&
                    gf::render::frameStampsReset::is_resolved();
    off.store(ok ? nullptr : "This game build does not name its time stamps for Kiln.", std::memory_order_release);
}
void invalidate() {
    generation.fetch_add(1, std::memory_order_release);
    core.reset();
}
void shutdown() {
    stopped.store(true, std::memory_order_release);
    core.close();
    auto& l = link();
    std::lock_guard lock(l.mu);
    l.reset.reset();
}
}  // namespace kui::work_time
