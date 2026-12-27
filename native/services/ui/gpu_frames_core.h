// SPDX-License-Identifier: MIT
// gate: binder localRender (gpu_frames.cpp's pure part: the sigdb names of the game client's graphics device counters it
// reads, and the reads' order; the reader is the binder's)
// kiln.render v8's GPU frame clock (0.2.0-dev.32.17, kiln#184): the pure part of gpu_frames.cpp. The layout sigdb
// captured for this build (feature render.gpu_frames), its checks, and one sample of the game's graphics device through
// an injected reader: the service reads the game's memory under SEH, the host tests (tests/gpu_frames_test.cpp) read a
// fake device. Nothing here writes, hooks or calls the game.
#pragma once
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>

#include "services/kiln_caps.h"
#include "services/kiln_render.h"

namespace kgpuframes {

// Every offset comes from sigdb (render.gpu_frames' constants); the vtable is a sigdb symbol's address.
struct Layout {
    int64_t app_target_renderer = 0;   // preview/app.target_renderer: the application's target renderer
    int64_t renderer_graph_owner = 0;  // render/renderer.graph_owner: the renderer's render-graph owner
    int64_t owner_device = 0;          // preview/owner.device: the owner's graphics device
    int64_t device_backend = 0;        // preview/device.backend: the device's backend object
    int64_t frame_next = 0;            // render/device.frame_next (u64)
    int64_t frame_submitted = 0;       // render/device.frame_submitted (u64)
    int64_t frame_completed = 0;       // render/device.frame_completed (u64)
    int64_t frames_in_flight = 0;      // render/device.frames_in_flight (u32)
    uintptr_t vulkan_vtable = 0;       // preview/VulkanBackendVtable: the backend's vtable on the Vulkan renderer
};

constexpr int64_t kFieldLimit = int64_t{1} << 20;  // limit: a field offset Kiln accepts from a capture (bytes)
constexpr uint32_t kFramesInFlightLimit = 16;      // limit: frames in flight Kiln believes (the builds measured: 2)

inline void say(char (&why)[128], const char* fmt, const char* a, long long b = 0) {
    std::snprintf(why, sizeof why, fmt, a, b);
}

// A captured layout Kiln can read: each field inside kFieldLimit and aligned for its width, the four counters apart,
// a vtable named. False: `why` names the first field that is not.
inline bool check(const Layout& L, char (&why)[128]) {
    why[0] = 0;
    struct Field {
        const char* name;
        int64_t at;
        int64_t bytes;
    };
    const Field fields[] = {
        {"preview/app.target_renderer", L.app_target_renderer, 8}, {"render/renderer.graph_owner", L.renderer_graph_owner, 8},
        {"preview/owner.device", L.owner_device, 8},               {"preview/device.backend", L.device_backend, 8},
        {"render/device.frame_next", L.frame_next, 8},             {"render/device.frame_submitted", L.frame_submitted, 8},
        {"render/device.frame_completed", L.frame_completed, 8},   {"render/device.frames_in_flight", L.frames_in_flight, 4},
    };
    for (const Field& f : fields) {
        if (f.at < 0 || f.at >= kFieldLimit || f.at % f.bytes) {
            say(why, "%s (%lld) is not a field Kiln reads", f.name, static_cast<long long>(f.at));
            return false;
        }
    }
    // the device's counters and frames in flight: four fields, none overlapping another
    for (size_t i = 4; i < 8; ++i)
        for (size_t j = i + 1; j < 8; ++j)
            if (fields[i].at < fields[j].at + fields[j].bytes && fields[j].at < fields[i].at + fields[i].bytes) {
                say(why, "%s overlaps another counter of the device (%lld)", fields[i].name, static_cast<long long>(fields[j].at));
                return false;
            }
    if (!L.vulkan_vtable) {
        say(why, "%s did not resolve", "preview/VulkanBackendVtable");
        return false;
    }
    return true;
}

// What one sample found.
enum class Got : uint32_t {
    ok,
    no_application,   // the character preview's frame link has not seen the game record a frame yet
    no_device,        // a pointer on the way is null (the renderer, its owner or the device is not up)
    fault,            // a read faulted (the application went away, or memory not as measured)
    not_vulkan,       // the device's backend is not the Vulkan backend sigdb names: not the device Kiln measured
    frames_in_flight, // frames in flight outside 1..kFramesInFlightLimit
    order,            // completed <= submitted <= next does not hold: not the counters Kiln measured
};

// The device is not as Kiln measured it: these say the layout is wrong for this build (the service lowers the row).
// The others are moments (before the first frame, while the device is made or goes away).
inline bool layout_wrong(Got g) { return g == Got::not_vulkan || g == Got::frames_in_flight || g == Got::order; }

inline const char* text_of(Got g) {
    switch (g) {
    case Got::ok: return "";
    case Got::no_application: return "no frame recorded yet: the game has not drawn a frame since Kiln started";
    case Got::no_device: return "the game's graphics device is not up";
    case Got::fault: return "reading the game's graphics device faulted";
    case Got::not_vulkan: return "the game's graphics device is not the Vulkan device Kiln measured (preview/VulkanBackendVtable)";
    case Got::frames_in_flight: return "the game's graphics device's frames in flight are not as Kiln measured (render/device.frames_in_flight)";
    case Got::order: return "the game's frame counters are not as Kiln measured (render/device.frame_*)";
    }
    return "unknown";
}

// Copies text into `to`, cut at room - 1 bytes (always NUL-terminated; Kiln's texts here are ASCII).
inline void copy_text(char* to, size_t room, const char* text) {
    if (!room) return;
    const size_t n = text ? strnlen(text, room - 1) : 0;
    if (n) std::memcpy(to, text, n);
    to[n] = 0;
}

// A record with no numbers and `detail` (size kept as sizeof).
inline void unavailable(KilnRenderGpuFrames* out, const char* detail) {
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    copy_text(out->detail, sizeof out->detail, detail);
}

// One sample of the device behind `app` (the application the frame link saw; 0: none yet). `read(at, out, bytes)`
// copies `bytes` of the game's memory at `at` and returns false when that faulted. The reads go in this order: the
// pointers, the backend's vtable, frames in flight, then completed, submitted and next. Each counter only grows and x64
// keeps loads in order, so that order gives completed <= submitted <= next with no retry; a sample that breaks it read
// fields that are not the counters. Fills `out` (available 1 and the numbers, or 0 and why) and returns what it found.
template <class Read>
Got sample(const Layout& L, uintptr_t app, Read&& read, KilnRenderGpuFrames* out,
           uintptr_t* graph = nullptr, uintptr_t* graphics = nullptr) {
    const auto fail = [&](Got g) {
        unavailable(out, text_of(g));
        return g;
    };
    if (!app) return fail(Got::no_application);
    uintptr_t renderer = 0, owner = 0, device = 0, backend = 0, vtable = 0;
    if (!read(app + L.app_target_renderer, &renderer, sizeof renderer)) return fail(Got::fault);
    if (!renderer) return fail(Got::no_device);
    if (!read(renderer + L.renderer_graph_owner, &owner, sizeof owner)) return fail(Got::fault);
    if (!owner) return fail(Got::no_device);
    if (!read(owner + L.owner_device, &device, sizeof device)) return fail(Got::fault);
    if (!device) return fail(Got::no_device);
    if (!read(device + L.device_backend, &backend, sizeof backend)) return fail(Got::fault);
    if (!backend) return fail(Got::no_device);
    if (!read(backend, &vtable, sizeof vtable)) return fail(Got::fault);
    if (vtable != L.vulkan_vtable) return fail(Got::not_vulkan);
    uint32_t fif = 0;
    if (!read(device + L.frames_in_flight, &fif, sizeof fif)) return fail(Got::fault);
    if (fif < 1 || fif > kFramesInFlightLimit) return fail(Got::frames_in_flight);
    uint64_t completed = 0, submitted = 0, next = 0;
    if (!read(device + L.frame_completed, &completed, sizeof completed) ||
        !read(device + L.frame_submitted, &submitted, sizeof submitted) || !read(device + L.frame_next, &next, sizeof next))
        return fail(Got::fault);
    if (completed > submitted || submitted > next) return fail(Got::order);
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    out->available = 1;
    out->next = next;
    out->submitted = submitted;
    out->completed = completed;
    out->frames_in_flight = fif;
    if (graph) *graph = owner;
    if (graphics) *graphics = device;
    return Got::ok;
}

// Why the clock is off in a dedicated server (the row's text there and the queries' detail).
constexpr const char kServerText[] =
    "a dedicated server has no graphics device: the GPU frame clock reads the game client's";

// render.gpu_frames as kiln.ui reports it when it is off although sigdb has it (the core reports the feature itself),
// and wrong-side in a server.
struct Readiness {
    bool client = true;           // a client process (a server has no graphics device)
    bool feature = false;         // KilnApi.feature("render.gpu_frames"): resolved on this build and not held
    bool layout = false;          // check() passed on what sigdb gave
    const char* layout_why = "";  // check()'s reason, or the name that did not come
    bool frame_link = false;      // the character preview's RecordFrame entry link is in (the way to the device)
    const char* link_why = "";    // why it is not
    bool layout_wrong = false;    // a sample found the device not as measured (this session)
    const char* wrong_why = "";
};
struct CapRow {
    uint32_t state = KILN_CAP_UNAVAILABLE;
    uint32_t reason = KILN_CAP_REASON_NONE;
    char text[160] = "";
    bool report = false;  // kiln.ui reports this row (false: it leaves the core's own row as it is)
};

// What kiln.ui reports for render.gpu_frames: wrong-side in a server (the feature is on no server's sigdb, so the core
// has no row of it there: without this one it would read as unknown); nothing while the core's row says it all (the
// feature off or held: the core's reason); unavailable when the layout check, the frame link or a sample turned it off.
inline CapRow capability_row(const Readiness& r) {
    CapRow row;
    if (!r.client) {
        row.report = true;
        row.reason = KILN_CAP_REASON_WRONG_SIDE;
        std::snprintf(row.text, sizeof row.text, "%s", kServerText);
        return row;
    }
    if (!r.feature) return row;
    row.report = true;
    if (!r.layout) {
        row.reason = KILN_CAP_REASON_SYMBOL_MISSING;
        std::snprintf(row.text, sizeof row.text, "the frame clock's layout: %s", r.layout_why ? r.layout_why : "");
    } else if (!r.frame_link) {
        row.reason = KILN_CAP_REASON_FAULTED;
        std::snprintf(row.text, sizeof row.text, "the character preview's frame link is not in: %s", r.link_why ? r.link_why : "");
    } else if (r.layout_wrong) {
        row.reason = KILN_CAP_REASON_FAULTED;
        std::snprintf(row.text, sizeof row.text, "%s", r.wrong_why ? r.wrong_why : "");
    } else {
        row.report = false;  // on: the core's row (available) stands
    }
    return row;
}

}  // namespace kgpuframes
