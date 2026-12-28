// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json (outlines, the overlay, Kiln's
// menu lines; nothing of it reaches another player); DESIGN 8.1 G15)
// kiln.render (native/core/abi/services/kiln_render.h): drawing for mods on the overlay's background list (under Kiln's
// own windows), and the camera the game renders with: read at camera/VisualFrameReady (pose, near, far, aspect and
// field of view of the live client world's renderer, stamped with vk_presents() so this frame's present matches it;
// sigdb client.d/camera.json, docs/re/client-render.md "Camera control and final renderer selection"), with
// ClientPlayerInput.camera (render/client.CameraWritten, client.d/render.json) supplying third-person distance and
// serving as the fallback whenever no matching rendered frame is present.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <mutex>
#include <vector>

#include "imgui.h"
#include "imgui_internal.h" // the same UTF-8 decoder as AddText, including malformed input's fallback glyph
#include "render_math.h"
#include "font_metrics.h"
#include "text_strike.h"
#include "text_style.h"
#include "theme.h"
#include "text_glyphs.h"
#include "game_functions/camera.g.h"
#include "game_functions/client.g.h"
#include "services/kiln_render.h"
#include "render_texture.h"
#include "faces.h"
#include "gpu_frames.h"
#include "frame_stages.h"
#include "terrain_region.h"
#include "mesh_draw.h"
#include "scene_surface.h"
#include "mesh_glow.h"
#include "model_colors.h"
#include "overlay.h"
#include "second_view.h"
#include "view_room.h"
#include "ui.h"
#include "work_time.h"

namespace kui {
std::atomic<uint32_t> g_render_demand{0};
}

namespace {
using namespace kui;

// ---- camera ----
struct CamLayout {
    int64_t cam_obj = 0;      // client game -> its camera object pointer
    int64_t cpi_camera = 0;   // ClientPlayerInput -> ClientCamera (WorldPosition 3 x int64 32.32)
    int64_t rotation = 0;     // ClientPlayerInput -> quaternion
    int64_t distance = 0, fov_y = 0, aspect = 0, near_plane = 0, far_plane = 0;
} L;

struct VisualLayout {
    int64_t client_world = 0;  // renderer -> live client world pointer (compared only, never dereferenced)
    int64_t pose_start = 0;    // renderer -> selected WorldTransform (pos[3] 32.32, rot[4], scale[3])
    int64_t proj_aspect = 0, proj_near = 0, proj_far = 0, proj_fov = 0;
} V;

struct CamData {
    int64_t pos[3];
    float rot[4];
    float distance, fov_y, aspect, near_plane, far_plane;
};

struct VisualPose {
    int64_t pos[3];
    float rot[4];
    float scale[3];
};
// kiln-game-value: sigdb camera/render.pose_start..pose_tail (WorldTransform: pos[3] s64, rot[4] f32, scale[3] f32)
static_assert(offsetof(VisualPose, rot) == 24 && offsetof(VisualPose, scale) == 40 &&
              offsetof(VisualPose, scale) + sizeof(VisualPose::scale) == 52,
              "WorldTransform: 52 value bytes (pos[3] 32.32, rot[4], scale[3])");

struct VisualData {
    int64_t pos[3];
    float rot[4];
    float aspect, near_plane, far_plane, fov_y;
    uint64_t presents;
};

// Copy data and its metadata under the same lock. Readers never wait on the render thread.
std::mutex g_cam_mu;
CamData g_cam{};
VisualData g_visual{};
bool g_visual_valid = false;
std::atomic<uint64_t> g_cam_frames{0}, g_cam_ms{0};
std::atomic<uint64_t> g_visual_frames{0}, g_visual_ms{0};
std::atomic<uint64_t> g_client_world{0};
std::atomic<uint64_t> g_camera_generation{0};  // world addresses can be reused
uintptr_t g_frame_renderer = 0;  // last valid VisualFrameReady in this session, guarded by g_cam_mu
std::atomic<uint64_t> g_draws{0};
std::atomic<bool> g_cam_on{false}, g_visual_on{false}, g_visual_faulted{false};
kiln::gate::functions::Subscription& cam_sub() {
    static auto* s = new kiln::gate::functions::Subscription;  // never destroyed: static dtors must not call into kiln-core at process exit
    return *s;
}
kiln::gate::functions::Subscription& visual_sub() {
    static auto* s = new kiln::gate::functions::Subscription;
    return *s;
}
const KilnGateFunctionsApi* render_gf_api() noexcept {
    if (const auto* t = kiln::gate::functions::bound()) return t;
    if (g_api && g_api->size >= offsetof(KilnApi, service) + sizeof(g_api->service) && g_api->service) {
        return kiln::gate::functions::bind_from(g_api);
    }
    return nullptr;
}
std::atomic<bool> g_cam_logged{false}, g_visual_logged{false};
constexpr double kFixed = 1.0 / 4294967296.0;  // WorldPosition: metres in 32.32 fixed point
constexpr uint64_t kCamFreshMs = 500;

bool read_cam(const uint8_t* cpi, CamData* out) {
    __try {
        std::memcpy(out->pos, cpi + L.cpi_camera, sizeof out->pos);
        std::memcpy(out->rot, cpi + L.rotation, sizeof out->rot);
        std::memcpy(&out->distance, cpi + L.distance, 4);
        std::memcpy(&out->fov_y, cpi + L.fov_y, 4);
        std::memcpy(&out->aspect, cpi + L.aspect, 4);
        std::memcpy(&out->near_plane, cpi + L.near_plane, 4);
        std::memcpy(&out->far_plane, cpi + L.far_plane, 4);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool read_visual_world(const uint8_t* renderer, uint64_t* out) {
    __try {
        std::memcpy(out, renderer + V.client_world, sizeof *out);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool read_visual_cam(const uint8_t* renderer, VisualPose* pose, VisualData* out) {
    __try {
        std::memcpy(pose, renderer + V.pose_start, offsetof(VisualPose, scale) + sizeof pose->scale);
        std::memcpy(&out->aspect, renderer + V.proj_aspect, sizeof out->aspect);
        std::memcpy(&out->near_plane, renderer + V.proj_near, sizeof out->near_plane);
        std::memcpy(&out->far_plane, renderer + V.proj_far, sizeof out->far_plane);
        std::memcpy(&out->fov_y, renderer + V.proj_fov, sizeof out->fov_y);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool cam_obj_present(uintptr_t game) {
    __try {
        return *reinterpret_cast<const void* const*>(game + L.cam_obj) != nullptr;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool finite_cam(const CamData& d) {
    for (float f : d.rot)
        if (!std::isfinite(f)) return false;
    const float len = d.rot[0] * d.rot[0] + d.rot[1] * d.rot[1] + d.rot[2] * d.rot[2] + d.rot[3] * d.rot[3];
    const float fov = krender::fov_radians(d.fov_y);
    return len > 0.5f && len < 2.0f && std::isfinite(d.fov_y) && d.fov_y > 0 &&
           fov > 0 && fov < 3.14159265f && std::isfinite(d.distance);
}

bool finite_visual(const VisualPose& p, const VisualData& d) {
    for (float f : p.rot)
        if (!std::isfinite(f)) return false;
    for (float s : p.scale)
        if (!std::isfinite(s) || std::fabs(s - 1.0f) > 1e-4f) return false;
    const float len2 = p.rot[0] * p.rot[0] + p.rot[1] * p.rot[1] + p.rot[2] * p.rot[2] + p.rot[3] * p.rot[3];
    return std::isfinite(len2) && len2 > 0.5f && len2 < 2.0f &&
           std::isfinite(d.fov_y) && d.fov_y >= 0.01f && d.fov_y <= 3.13159265f &&
           std::isfinite(d.aspect) && d.aspect >= 0.05f && d.aspect <= 20.0f &&
           std::isfinite(d.near_plane) && d.near_plane > 0.0f &&
           std::isfinite(d.far_plane) && d.far_plane > d.near_plane;
}

// Frame preparation (camera/VisualFrameReady), after the scene view was built and the projection descriptor stored:
// renderer (rsi). Captures the live client world's rendered camera, stamped with vk_presents() before this frame's
// present increments it. Read only.
void on_frame_ready(const kiln::gate::functions::camera::visualFrameReady::tap_frameReady::Event& ev) {
    const auto generation = g_camera_generation.load(std::memory_order_acquire);
    const uint64_t live = g_client_world.load(std::memory_order_acquire);
    if (!ev.renderer || !live || g_visual_faulted.load(std::memory_order_acquire)) return;
    const auto* renderer = static_cast<const uint8_t*>(ev.renderer);
    uint64_t world = 0;
    if (!read_visual_world(renderer, &world)) {
        if (!g_visual_faulted.exchange(true, std::memory_order_acq_rel))
            logf(KILN_LOG_WARN, "render: reading the renderer's client world at VisualFrameReady faulted: falling back to the input camera until the next world");
        return;
    }
    if (world != live) return;
    VisualPose pose{};
    VisualData d{};
    if (!read_visual_cam(renderer, &pose, &d)) {
        if (!g_visual_faulted.exchange(true, std::memory_order_acq_rel))
            logf(KILN_LOG_WARN, "render: reading the rendered camera at VisualFrameReady faulted: falling back to the input camera until the next world");
        return;
    }
    if (!finite_visual(pose, d)) {
        std::lock_guard lk(g_cam_mu);
        g_visual_valid = false;
        return;
    }
    const float norm = std::sqrt(pose.rot[0] * pose.rot[0] + pose.rot[1] * pose.rot[1] + pose.rot[2] * pose.rot[2] + pose.rot[3] * pose.rot[3]);
    for (int i = 0; i < 3; ++i) d.pos[i] = pose.pos[i];
    for (int i = 0; i < 4; ++i) d.rot[i] = pose.rot[i] / norm;
    d.presents = vk_presents();
    {
        std::lock_guard lk(g_cam_mu);
        if (g_client_world.load(std::memory_order_acquire) != live || generation != g_camera_generation.load()) return;
        g_frame_renderer = reinterpret_cast<uintptr_t>(renderer);
        g_visual = d;
        g_visual_valid = true;
        g_visual_frames.fetch_add(1, std::memory_order_relaxed);
        g_visual_ms.store(GetTickCount64(), std::memory_order_relaxed);
    }
    if (!g_visual_logged.exchange(true, std::memory_order_relaxed))
        logf(KILN_LOG_INFO, "render: first rendered camera at (%.1f, %.1f, %.1f) m, rotation (%.3f, %.3f, %.3f, %.3f), fov %g rad, "
             "aspect %g, near %g, far %g (present %llu)", d.pos[0] * kFixed, d.pos[1] * kFixed, d.pos[2] * kFixed, d.rot[0],
             d.rot[1], d.rot[2], d.rot[3], d.fov_y, d.aspect, d.near_plane, d.far_plane, static_cast<unsigned long long>(d.presents));
}

void KILN_CALL on_camera_world(const KilnWorldEvent* e, void*) {
    if (!e || e->kind != KILN_WORLD_CLIENT) return;
    // Models and watches end with the world they were made in, never at a start: a mod told of the new world before
    // this handler has already made its own for it.
    if (e->event != KILN_WORLD_STARTED) stages::invalidate(KILN_RENDER_STAGES_NO_FRAME);
    if (e->event != KILN_WORLD_STARTED && e->event != KILN_WORLD_STOPPING) return;
    std::lock_guard lk(g_cam_mu);
    g_frame_renderer = 0;
    g_visual_valid = false;
    const bool started = e->event == KILN_WORLD_STARTED;
    if (started) g_visual_faulted.store(false, std::memory_order_release);
    g_client_world.store(started ? static_cast<uint64_t>(e->world) : 0, std::memory_order_release);
    g_camera_generation.fetch_add(1, std::memory_order_release);
}

// Main thread, after the client wrote ClientPlayerInput.camera: clientGame (rbp) = the client game,
// playerInput (r14) = the local player's ClientPlayerInput. Read only.
void on_camera_written(const kiln::gate::functions::client::inputWriter::tap_cameraWritten::Event& ev) {
    if (!ev.clientGame || !ev.playerInput || !cam_obj_present(reinterpret_cast<uintptr_t>(ev.clientGame))) return;  // no camera object: nothing was written this frame
    CamData d;
    if (!read_cam(static_cast<const uint8_t*>(ev.playerInput), &d) || !finite_cam(d)) return;
    const float norm = std::sqrt(d.rot[0] * d.rot[0] + d.rot[1] * d.rot[1] + d.rot[2] * d.rot[2] + d.rot[3] * d.rot[3]);
    for (float& r : d.rot) r /= norm;
    {
        std::lock_guard lk(g_cam_mu);
        g_cam = d;
        g_cam_frames.fetch_add(1, std::memory_order_relaxed);
        g_cam_ms.store(GetTickCount64(), std::memory_order_relaxed);
    }
    if (!g_cam_logged.exchange(true))
        logf(KILN_LOG_INFO, "render: first camera at (%.1f, %.1f, %.1f) m, rotation (%.3f, %.3f, %.3f, %.3f), fov %g, aspect %g, "
             "near %g, far %g, distance %g", d.pos[0] * kFixed, d.pos[1] * kFixed, d.pos[2] * kFixed, d.rot[0], d.rot[1],
             d.rot[2], d.rot[3], d.fov_y, d.aspect, d.near_plane, d.far_plane, d.distance);
}

// Prefer the rendered-frame camera from VisualFrameReady when it was stamped on the immediately preceding present
// count (stamp + 1 == vk_presents()) and is fresh; otherwise fall back to ClientPlayerInput.camera. distance always
// comes from the input camera.
bool snapshot(CamData* out, uint64_t* frames, uint64_t* age) {
    if (!g_cam_on && !g_visual_on) return false;
    std::unique_lock lk(g_cam_mu, std::try_to_lock);
    if (!lk.owns_lock()) return false;
    const uint64_t now = GetTickCount64();
    const uint64_t in_frames = g_cam_frames.load(std::memory_order_relaxed);
    const uint64_t in_written = g_cam_ms.load(std::memory_order_relaxed);
    const uint64_t in_age = now >= in_written ? now - in_written : 0;
    const bool has_input = g_cam_on && in_frames > 0;
    const CamData input = g_cam;
    const uint64_t vis_frames = g_visual_frames.load(std::memory_order_relaxed);
    const uint64_t vis_written = g_visual_ms.load(std::memory_order_relaxed);
    const uint64_t vis_age = now >= vis_written ? now - vis_written : 0;
    const bool has_visual = g_visual_valid && vis_frames > 0;
    const VisualData vis = g_visual;
    lk.unlock();

    const uint64_t now_presents = vk_presents();
    if (has_visual && now_presents > 0 && vis.presents == now_presents - 1 && vis_age <= kCamFreshMs) {
        for (int i = 0; i < 3; ++i) out->pos[i] = vis.pos[i];
        std::memcpy(out->rot, vis.rot, sizeof out->rot);
        out->distance = (has_input && in_age <= kCamFreshMs) ? input.distance : 0.0f;
        out->fov_y = vis.fov_y;
        out->aspect = vis.aspect;
        out->near_plane = vis.near_plane;
        out->far_plane = vis.far_plane;
        *frames = vis_frames;
        *age = vis_age;
        return true;
    }
    if (!has_input) return false;
    *out = input;
    *frames = in_frames;
    *age = in_age;
    return true;
}

bool math_camera(krender::Camera* m, uint64_t* age_out = nullptr) {
    CamData d;
    uint64_t frames = 0, age = 0;
    if (!snapshot(&d, &frames, &age)) return false;
    if (age_out) *age_out = age;
    for (int i = 0; i < 3; ++i) m->pos[i] = static_cast<double>(d.pos[i]) * kFixed;
    std::memcpy(m->rot, d.rot, sizeof m->rot);
    m->fov_y = krender::fov_radians(d.fov_y);
    m->near_plane = std::isfinite(d.near_plane) && d.near_plane > 0.01f ? d.near_plane : 0.05f;
    return age <= kCamFreshMs;
}

// ---- drawing ----
ImU32 col(uint32_t rgba) {
    return IM_COL32((rgba >> 24) & 0xFF, (rgba >> 16) & 0xFF, (rgba >> 8) & 0xFF, rgba & 0xFF);
}
ImDrawList* dl() {
    if (!in_frame()) return nullptr;
    g_draws.fetch_add(1, std::memory_order_relaxed);
    return ImGui::GetBackgroundDrawList();
}
bool sane(float v) { return std::isfinite(v) && v > -1e6f && v < 1e6f; }
bool sane2(float x, float y) { return sane(x) && sane(y); }

struct Holder {
    KilnHandle handle;
    KilnOwner owner;
};
std::mutex g_mu;
std::vector<Holder> g_holders;
uint32_t g_surfaces = 0;  // live, shown scene surfaces (scene_surface.cpp): the overlay draws for them as for a holder
uint32_t demand_locked() { return static_cast<uint32_t>(g_holders.size()) + g_surfaces; }

KilnResult KILN_CALL t_status(KilnRenderStatus* out) {
    if (!out || out->size < sizeof(KilnRenderStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    out->camera = (g_cam_on || g_visual_on) ? 1 : 0;
    CamData d;
    uint64_t frames = 0, age = 0;
    out->camera_valid = snapshot(&d, &frames, &age) && age <= kCamFreshMs ? 1 : 0;
    const uint64_t vf = g_visual_frames.load(std::memory_order_relaxed);
    out->camera_frames = vf > 0 ? vf : g_cam_frames.load(std::memory_order_relaxed);
    out->draws = g_draws.load(std::memory_order_relaxed);
    std::lock_guard lk(g_mu);
    out->frame_holders = static_cast<uint32_t>(g_holders.size());
    return KILN_OK;
}

KilnResult KILN_CALL t_acquire(KilnOwner owner, KilnHandle* out) {
    if (!overlay_drawing_on()) return KILN_ERR_UNAVAILABLE;
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lk(g_mu);
    if (owner_gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206 (owner_retire.cpp)
    const KilnHandle h = next_handle();
    g_holders.push_back({h, owner});
    g_render_demand.store(demand_locked(), std::memory_order_relaxed);
    if (out) *out = h;
    return KILN_OK;
}

KilnResult KILN_CALL t_release(KilnHandle h) {
    std::lock_guard lk(g_mu);
    const size_t n = g_holders.size();
    std::erase_if(g_holders, [&](const Holder& x) { return x.handle == h; });
    g_render_demand.store(demand_locked(), std::memory_order_relaxed);
    return g_holders.size() < n ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL t_camera(KilnRenderCamera* out) {
    if (!out || out->size < sizeof(KilnRenderCamera)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    const bool avail = g_cam_on || g_visual_on;
    out->available = avail ? 1 : 0;
    if (!avail) return KILN_ERR_UNAVAILABLE;
    CamData d;
    uint64_t frames = 0, age = 0;
    if (!snapshot(&d, &frames, &age)) return KILN_OK;  // hooked, nothing written yet (menu)
    for (int i = 0; i < 3; ++i) out->position[i] = static_cast<double>(d.pos[i]) * kFixed;
    std::memcpy(out->rotation, d.rot, sizeof out->rotation);
    out->fov_y = krender::fov_radians(d.fov_y);
    out->aspect = d.aspect;
    out->near_plane = d.near_plane;
    out->far_plane = d.far_plane;
    out->distance = d.distance;
    out->frame = frames;
    out->age_ms = static_cast<uint32_t>(std::min<uint64_t>(age, 0xFFFFFFFFu));
    out->valid = age <= kCamFreshMs ? 1 : 0;
    return KILN_OK;
}

bool KILN_CALL t_world_to_screen(const double world[3], float w, float h, float out[3]) {
    if (!world || !out) return false;
    out[0] = out[1] = out[2] = 0;
    krender::Camera m;
    if (!math_camera(&m)) return false;
    if (w <= 0 || h <= 0) {
        KilnUiStatus s{};
        s.size = sizeof s;
        vk_status(&s);
        w = static_cast<float>(s.width);
        h = static_cast<float>(s.height);
        if (w <= 0 || h <= 0) return false;
    }
    return krender::project(m, world, w, h, out);
}

void KILN_CALL t_line(float x0, float y0, float x1, float y1, uint32_t rgba, float th) {
    if (!sane2(x0, y0) || !sane2(x1, y1) || !sane(th)) return;
    if (ImDrawList* d = dl()) d->AddLine(ImVec2(x0, y0), ImVec2(x1, y1), col(rgba), th > 0 ? th : 1.0f);
}

void KILN_CALL t_rect(float x0, float y0, float x1, float y1, uint32_t rgba, float rounding, float th, int32_t filled) {
    if (!sane2(x0, y0) || !sane2(x1, y1) || !sane(rounding) || !sane(th)) return;
    ImDrawList* d = dl();
    if (!d) return;
    if (filled) d->AddRectFilled(ImVec2(x0, y0), ImVec2(x1, y1), col(rgba), rounding);
    else d->AddRect(ImVec2(x0, y0), ImVec2(x1, y1), col(rgba), rounding, 0, th > 0 ? th : 1.0f);
}

void KILN_CALL t_circle(float x, float y, float r, uint32_t rgba, int32_t seg, float th, int32_t filled) {
    if (!sane2(x, y) || !sane(r) || r <= 0 || !sane(th)) return;
    ImDrawList* d = dl();
    if (!d) return;
    seg = std::clamp(seg, 0, 256);
    if (filled) d->AddCircleFilled(ImVec2(x, y), r, col(rgba), seg);
    else d->AddCircle(ImVec2(x, y), r, col(rgba), seg, th > 0 ? th : 1.0f);
}

void KILN_CALL t_triangle(float x0, float y0, float x1, float y1, float x2, float y2, uint32_t rgba, float th, int32_t filled) {
    if (!sane2(x0, y0) || !sane2(x1, y1) || !sane2(x2, y2) || !sane(th)) return;
    ImDrawList* d = dl();
    if (!d) return;
    if (filled) d->AddTriangleFilled(ImVec2(x0, y0), ImVec2(x1, y1), ImVec2(x2, y2), col(rgba));
    else d->AddTriangle(ImVec2(x0, y0), ImVec2(x1, y1), ImVec2(x2, y2), col(rgba), th > 0 ? th : 1.0f);
}

void KILN_CALL t_polyline(const float* xy, uint32_t count, uint32_t rgba, float th, int32_t closed, int32_t filled) {
    if (!in_frame() || !xy || count < 2 || count > 4096 || !sane(th)) return;
    thread_local std::vector<ImVec2> pts;
    pts.clear();
    for (uint32_t i = 0; i < count; ++i) {
        if (!sane2(xy[2 * i], xy[2 * i + 1])) return;
        pts.emplace_back(xy[2 * i], xy[2 * i + 1]);
    }
    ImDrawList* d = dl();
    if (!d) return;
    if (filled && count >= 3) d->AddConvexPolyFilled(pts.data(), static_cast<int>(count), col(rgba));
    else d->AddPolyline(pts.data(), static_cast<int>(count), col(rgba), th > 0 ? th : 1.0f, closed ? ImDrawFlags_Closed : 0);
}

void KILN_CALL t_text(float x, float y, uint32_t rgba, float size, uint32_t flags, KilnStr s) {
    if (!sane2(x, y) || !s.ptr || !s.len) return;
    kui::note_text(s.ptr, s.len);
    ImDrawList* d = dl();
    if (!d) return;
    ImFont* font = ImGui::GetFont();
    const float fs = size > 0 ? std::min(size, 512.0f) : ImGui::GetFontSize();
    if (flags & (KILN_RENDER_TEXT_CENTER_X | KILN_RENDER_TEXT_CENTER_Y | KILN_RENDER_TEXT_RIGHT)) {
        const ImVec2 sz = font->CalcTextSizeA(fs, FLT_MAX, 0.0f, s.ptr, s.ptr + s.len);
        if (flags & KILN_RENDER_TEXT_RIGHT) x -= sz.x;
        else if (flags & KILN_RENDER_TEXT_CENTER_X) x -= sz.x * 0.5f;
        if (flags & KILN_RENDER_TEXT_CENTER_Y) y -= sz.y * 0.5f;
    }
    x = std::floor(x);
    y = std::floor(y);
    const ImU32 shade = IM_COL32(0, 0, 0, (rgba & 0xFF) * 3 / 4);
    const auto pass = [&](float dx, float dy, ImU32 color) {  // the text, with its own bar when struck
        d->AddText(font, fs, ImVec2(x + dx, y + dy), color, s.ptr, s.ptr + s.len);
        if (striking()) strike_lines(d, font, fs, ImVec2(x + dx, y + dy), color, s.ptr, s.ptr + s.len, 0.0f);
    };
    if (flags & KILN_RENDER_TEXT_OUTLINE) {
        for (const ImVec2 o : {ImVec2(-1, 0), ImVec2(1, 0), ImVec2(0, -1), ImVec2(0, 1)}) pass(o.x, o.y, shade);
    } else if (flags & KILN_RENDER_TEXT_SHADOW) {
        pass(1, 1, shade);
    }
    pass(0, 0, col(rgba));
}

// ImGui rounds a requested bake size to an integer: sub-half-pixel text becomes a zero-size bake, while very large
// sizes can exhaust the atlas. Bound only the rasterization, not the UI-unit size or the resulting glyph geometry.
float text_bake_pixels(float pixels) { return std::clamp(pixels, 1.0f, 512.0f); }
void styled_glyph(ImDrawList* d, ImFont* font, float pixels, ImVec2 pos, ImU32 color, const char* begin, size_t bytes) {
    if (!std::isfinite(pos.x) || !std::isfinite(pos.y)) return;
    if (pixels >= 1.0f && pixels <= 512.0f && sane2(pos.x, pos.y)) {
        d->AddText(font, pixels, pos, color, begin, begin + bytes);
        return;
    }
    unsigned int cp = 0;
    ImTextCharFromUtf8(&cp, begin, begin + bytes);
    auto* baked = font->GetFontBaked(text_bake_pixels(pixels));
    const auto* glyph = baked->FindGlyph(static_cast<ImWchar>(cp));
    if (!glyph || !glyph->Visible) return;
    const float scale = pixels / baked->Size;
    if (!(d->Flags & ImDrawFlags_TextNoPixelSnap)) { pos.x = std::trunc(pos.x); pos.y = std::trunc(pos.y); }
    const ImVec2 min(pos.x + glyph->X0 * scale, pos.y + glyph->Y0 * scale);
    const ImVec2 max(pos.x + glyph->X1 * scale, pos.y + glyph->Y1 * scale);
    if (!std::isfinite(min.x) || !std::isfinite(min.y) || !std::isfinite(max.x) || !std::isfinite(max.y)) return;
    if (glyph->Colored) color |= ~IM_COL32_A_MASK;
    d->AddImage(font->OwnerAtlas->TexRef, min, max, ImVec2(glyph->U0, glyph->V0), ImVec2(glyph->U1, glyph->V1), color);
}

KilnResult KILN_CALL t_text_styled(uint32_t id, float x, float y, const char* text, float size_units, uint32_t flags) {
    if (!sane2(x, y) || !text || !std::isfinite(size_units)) return KILN_ERR_INVALID_ARGUMENT;
    if (!in_frame()) return KILN_ERR_WRONG_THREAD;
    const size_t len = std::strlen(text);
    if (!len) return KILN_OK;
    ImDrawList* d = dl();
    if (!d || styled_text(d, id, x, y, text, len, size_units, flags, nullptr, nullptr, striking()) != KILN_OK)
        t_text(x, y, 0xffffffffu, size_units, 0, {text, len});
    return KILN_OK;
}

void KILN_CALL t_text_size(KilnStr s, float size, float* w, float* h) {
    if (w) *w = 0;
    if (h) *h = 0;
    if (!in_frame() || !s.ptr) return;
    const float fs = size > 0 ? std::min(size, 512.0f) : ImGui::GetFontSize();
    const ImVec2 v = ImGui::GetFont()->CalcTextSizeA(fs, FLT_MAX, 0.0f, s.ptr, s.ptr + s.len);
    if (w) *w = v.x;
    if (h) *h = v.y;
}

void KILN_CALL t_image(KilnHandle img, float x0, float y0, float x1, float y1, float u0, float v0, float u1, float v1, uint32_t tint) {
    if (!sane2(x0, y0) || !sane2(x1, y1) || !sane2(u0, v0) || !sane2(u1, v1)) return;
    if (!in_frame()) return;
    ImTextureRef tex;
    if (!image_texture(img, &tex)) return;  // not uploaded yet (the frame after image_load) or freed
    if (ImDrawList* d = dl()) d->AddImage(tex, ImVec2(x0, y0), ImVec2(x1, y1), ImVec2(u0, v0), ImVec2(u1, v1), col(tint));
}

// v6 (0.2.0-dev.32.14): an image over any four-sided area (a picture on a plane in the world: Kiln.Ui's WorldDraw.Image)
void KILN_CALL t_image_quad(KilnHandle img, const float* xy, const float* uv, uint32_t tint) {
    if (!xy || !uv) return;
    for (int i = 0; i < 4; ++i)
        if (!sane2(xy[2 * i], xy[2 * i + 1]) || !sane2(uv[2 * i], uv[2 * i + 1])) return;
    if (!in_frame()) return;
    ImTextureRef tex;
    if (!image_texture(img, &tex)) return;
    if (ImDrawList* d = dl())
        d->AddImageQuad(tex, ImVec2(xy[0], xy[1]), ImVec2(xy[2], xy[3]), ImVec2(xy[4], xy[5]), ImVec2(xy[6], xy[7]), ImVec2(uv[0], uv[1]),
                        ImVec2(uv[2], uv[3]), ImVec2(uv[4], uv[5]), ImVec2(uv[6], uv[7]), col(tint));
}

const KilnRenderApi kTable = {
    {sizeof(KilnRenderApi), KILN_RENDER_VERSION},
    &t_status, &t_acquire, &t_release, &t_camera, &t_world_to_screen,
    &t_line, &t_rect, &t_circle, &t_triangle, &t_polyline, &t_text, &t_text_size, &t_image,
    // v2 (0.2.0-dev.30.3): outlines, outline.cpp
    // (recorded with the Gate under their caller: gate_kind.cpp, the client-owned kind localRender)
    &kui::gate_outline_add, &kui::outline_info, &kui::gate_outline_remove, &kui::gate_outline_clear, &kui::outline_status,
    &t_text_styled, // v4 (0.2.0-dev.32.2): game text styles
    &kui::outline_shape, &kui::outline_shape_status,  // v5 (0.2.0-dev.32.13): through-walls shapes, outline.cpp
    // v6 (0.2.0-dev.32.14): image_quad, render textures and frame capture (render_texture.cpp)
    &t_image_quad, &kui::rtex::create, &kui::rtex::capture, &kui::rtex::info, &kui::rtex::image, &kui::rtex::read,
    &kui::rtex::release, &kui::rtex::clear, &kui::rtex::status,
    // v7 (0.2.0-dev.32.16): world faces (faces.cpp, faces_depth.cpp)
    &kui::faces::create, &kui::faces::set, &kui::faces::options, &kui::faces::info, &kui::faces::release, &kui::faces::clear,
    &kui::faces::status,
    &kui::gpu_frames::query,  // v8 (0.2.0-dev.32.17): the GPU frame clock (gpu_frames.cpp)
    // 0.2.0-dev.33.3, appended without a version bump: scene surfaces (scene_surface.cpp)
    &kui::scene::create, &kui::scene::info, &kui::scene::release, &kui::scene::clear, &kui::scene::status,
    // 0.2.0-dev.33.10, appended without a version bump: held-weapon mesh glow (mesh_glow.cpp, kiln#325)
    &kui::mglow::set, &kui::mglow::clear, &kui::mglow::clear_owner, &kui::mglow::status,
    // 1.0, appended without a version bump: whole-character overlays (overlay.cpp)
    &kui::overlay::image_create, &kui::overlay::image_destroy, &kui::overlay::set, &kui::overlay::clear_owner,
    &kui::overlay::status,
    // 0.2.0-dev.33.28: colours and glow of one entity's model (model_colors.cpp)
    &kui::mcolor::set, &kui::mcolor::clear, &kui::mcolor::clear_owner, &kui::mcolor::status,
    // 1.0, appended without a version bump: a mod's own picture on a texture (render_texture.cpp, #440)
    &kui::rtex::set_pixels, &kui::rtex::set_png, &kui::rtex::reads,
    &kui::scene::probe, &kui::scene::probe_read,
    &kui::stages::watch, &kui::stages::read,
    &kui::mesh::submit, &kui::mesh::read, &kui::mesh::material,
    &kui::rtex::texture_photo,
    &kui::region::request, &kui::region::read,
    &kui::rtex::camera_photo,
    &kui::outline_set_color, &kui::outline_color, &kui::outline_colors, &kui::outline_copy,  // 1.0: outline.cpp
    &kui::wview::query,  // room for a second view of the world (view_room.cpp)
    &kui::mesh::texture, &kui::mesh::texture_read, &kui::work_time::read,  // 1.0: mesh_draw.cpp, work_time.cpp
    &kui::wview::view_set, &kui::wview::view_read,  // 1.0: a second view of the world (second_view.cpp)
};
// kiln-game-value: not a game value: the size of Kiln's own kiln.render C ABI table (kiln_render.h)
static_assert(sizeof(kTable) == 648 && offsetof(KilnRenderApi, gpu_frames) == 304 && offsetof(KilnRenderApi, surface_create) == 312 &&
              offsetof(KilnRenderApi, glow_set) == 352 && offsetof(KilnRenderApi, overlay_image_create) == 384 &&
              offsetof(KilnRenderApi, model_colors_set) == 424 && offsetof(KilnRenderApi, texture_set_pixels) == 456,
              "kiln.render v9 with scene surfaces (33.3), mesh glow (33.10), overlays (1.0), model colours (33.28) and the "
              "pixel upload, surface probes, frame watches, meshes, materials, photos, terrain, outline colours and copies, the room for "
              "a second view, pictures on meshes, the cost of a frame and second views (1.0): 648 bytes");

bool cst(const char* n, int64_t* out) { return g_api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK; }
bool feat(const char* n) { return g_api->feature(KilnStr{n, std::strlen(n)}); }

bool visual_layout_ok(VisualLayout* out) {
    constexpr int64_t kMaxOff = int64_t(1) << 26;
    int64_t client_world = 0, pose_start = 0, pose_b1 = 0, pose_b2 = 0, pose_tail = 0;
    int64_t sel_near = 0, sel_far = 0, sel_fov = 0;
    int64_t proj_aspect = 0, proj_near = 0, proj_far = 0, proj_fov = 0;
    const bool resolved =
        cst("camera/render.client_world", &client_world) && cst("camera/render.pose_start", &pose_start) &&
        cst("camera/render.pose_block1", &pose_b1) && cst("camera/render.pose_block2", &pose_b2) &&
        cst("camera/render.pose_tail", &pose_tail) && cst("camera/render.near", &sel_near) &&
        cst("camera/render.far", &sel_far) && cst("camera/render.selected_fov", &sel_fov) &&
        cst("camera/render.proj_aspect", &proj_aspect) && cst("camera/render.proj_near", &proj_near) &&
        cst("camera/render.proj_far", &proj_far) && cst("camera/render.proj_fov", &proj_fov);
    if (!resolved) return false;
    for (int64_t v : {client_world, pose_start, pose_b1, pose_b2, pose_tail, sel_near, sel_far, sel_fov,
                      proj_aspect, proj_near, proj_far, proj_fov})
        if (v <= 0 || v >= kMaxOff) return false;
    if (pose_b1 != pose_start + 16 || pose_b2 != pose_start + 32 || pose_tail != pose_start + 48) return false;
    if (sel_near != pose_start + 56 || sel_far != sel_near + 4 || sel_fov != sel_near + 8) return false;
    if (proj_near != proj_aspect + 4 || proj_far != proj_aspect + 8 || proj_fov != proj_aspect + 12) return false;
    if (client_world + 8 > pose_start || pose_start + 56 + 12 > proj_aspect - 4) return false;
    out->client_world = client_world;
    out->pose_start = pose_start;
    out->proj_aspect = proj_aspect;
    out->proj_near = proj_near;
    out->proj_far = proj_far;
    out->proj_fov = proj_fov;
    return true;
}

}  // namespace

namespace kui {

bool render_frame_camera(double eye[3], double forward[3], double* distance) {
    // Serialize the whole guarded read with world retirement, including address reuse.
    std::lock_guard lk(g_cam_mu);
    const auto* renderer = reinterpret_cast<const uint8_t*>(g_frame_renderer);
    const uint64_t live = g_client_world.load(std::memory_order_acquire);
    uint64_t world = 0;
    VisualPose pose{};
    VisualData d{};
    if (!renderer || !live || g_visual_faulted.load(std::memory_order_acquire) || !read_visual_world(renderer, &world) ||
        world != live || !read_visual_cam(renderer, &pose, &d) || !finite_visual(pose, d)) return false;
    const float norm = std::sqrt(pose.rot[0] * pose.rot[0] + pose.rot[1] * pose.rot[1] + pose.rot[2] * pose.rot[2] + pose.rot[3] * pose.rot[3]);
    const float rot[4] = {pose.rot[0] / norm, pose.rot[1] / norm, pose.rot[2] / norm, pose.rot[3] / norm};
    const double ahead[3] = {0, 0, 1};
    for (int i = 0; i < 3; ++i) eye[i] = static_cast<double>(pose.pos[i]) * kFixed;
    krender::quat_rotate(rot, ahead, forward);
    *distance = g_cam_on && g_cam_frames.load(std::memory_order_relaxed) ? g_cam.distance : 0.0;
    return true;
}

bool render_install() {
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = render_gf_api();
    const bool ok = feat("render.camera") && gf::client::inputWriter::tap_cameraWritten::is_resolved(gf_api) &&
                    cst("render/client.cam.obj", &L.cam_obj) && cst("render/client.cpi.camera", &L.cpi_camera) &&
                    cst("render/client.cpi.rotation", &L.rotation) && cst("render/client.cpi.distance", &L.distance) &&
                    cst("render/client.cpi.fov_y", &L.fov_y) && cst("render/client.cpi.aspect", &L.aspect) &&
                    cst("render/client.cpi.near", &L.near_plane) && cst("render/client.cpi.far", &L.far_plane);
    if (!ok) {
        logf(KILN_LOG_WARN, "render: the game's camera is not found on this build (feature render.camera off): screen drawing works, "
             "world positions do not");
    } else {
        auto sub = gf::client::inputWriter::tap_cameraWritten::observe(
            gf_api, g_owner, &on_camera_written, /*priority=*/0, /*flags=*/0, "render/client.CameraWritten");
        g_cam_on = static_cast<bool>(sub);
        if (g_cam_on) {
            cam_sub() = std::move(sub);
            logf(KILN_LOG_INFO, "render: camera hooked (read only)");
        } else {
            logf(KILN_LOG_ERROR, "render: hooking the camera failed (%d): world positions do not work", static_cast<int>(sub.status()));
        }
    }
    VisualLayout vl{};
    const bool have_world = g_api->size >= offsetof(KilnApi, subscribe_world) + sizeof(g_api->subscribe_world) && g_api->subscribe_world;
    if (have_world && feat("camera.rendered_snapshot") &&
        gf::camera::visualFrameReady::tap_frameReady::is_resolved(gf_api) && visual_layout_ok(&vl)) {
        V = vl;
        if (g_api->size >= offsetof(KilnApi, world) + sizeof(g_api->world) && g_api->world) {
            if (const uintptr_t w = g_api->world(KILN_WORLD_CLIENT))
                g_client_world.store(static_cast<uint64_t>(w), std::memory_order_release);
        }
        KilnHandle wh = 0;
        if (g_api->subscribe_world(g_owner, &on_camera_world, nullptr, &wh) == KILN_OK) {
            auto vsub = gf::camera::visualFrameReady::tap_frameReady::observe(
                gf_api, g_owner, &on_frame_ready, /*priority=*/0, /*flags=*/0, "render/client.VisualFrameReady");
            if (vsub) {
                visual_sub() = std::move(vsub);
                g_visual_on.store(true, std::memory_order_release);
                logf(KILN_LOG_INFO, "render: rendered-frame camera hooked at VisualFrameReady (read only)");
            } else {
                logf(KILN_LOG_WARN, "render: hooking VisualFrameReady failed (%d): falling back to the input camera",
                     static_cast<int>(vsub.status()));
            }
        }
    }
    return g_cam_on || g_visual_on;
}

// Struck-through styled text: one bar per line of the plan's glyphs (blanks at a line's end left out), in the pass's colour.
static void strike_plan(ImDrawList* d, ImFont* font, const textstyle::Plan& plan, const textstyle::Pass& pass) {
    const StrikeBar bar = strike_bar(font, plan.pixels);
    const float bake = text_bake_pixels(plan.pixels);
    for (size_t i = 0; i < plan.glyphs.size();) {
        const textstyle::Glyph& first = plan.glyphs[i];
        const textstyle::Glyph* last = nullptr;
        for (; i < plan.glyphs.size() && plan.glyphs[i].y == first.y; ++i)
            if (const char c = plan.text[plan.glyphs[i].at]; c != ' ' && c != '\t') last = &plan.glyphs[i];
        if (!last) continue;
        const char* begin = plan.text.data() + last->at;
        const float advance = font->CalcTextSizeA(bake, FLT_MAX, 0.0f, begin, begin + last->bytes).x * (plan.pixels / bake);
        const float x0 = std::trunc(pass.x + first.x), x1 = pass.x + last->x + advance;
        const float y0 = std::trunc(pass.y + first.y) + bar.top;
        if (std::isfinite(x0) && std::isfinite(x1) && std::isfinite(y0))
            d->AddRectFilled(ImVec2(x0, y0), ImVec2(x1, y0 + bar.thick), col(pass.color));
    }
}

// A kiln.render text style on `d` (null: measured only): the game's styles (style.cpp's cache) and Kiln's game-look type
// scale (KILN_TEXT_STYLE_UI_*, resolved by kiln.ui.theme). KILN_ERR_NOT_FOUND: NONE, unknown or not available (the caller
// draws its plain text). t_text_styled and kiln.ui.theme's text draw with it.
KilnResult styled_text(ImDrawList* d, uint32_t id, float x, float y, const char* text, size_t len, float size_units,
                       uint32_t flags, float* w, float* h, bool strike) {
    if (w) *w = 0;
    if (h) *h = 0;
    if (!text || !len) return KILN_OK;
    textstyle::Style style;
    float unit_pixels = 0;
    if (textstyle::is_ui_style(id)) {
        textstyle::UiResolved r;
        const auto resolve = textstyle::ui_resolver();
        if (!resolve || !resolve(id, &r) || !r.style.available) return KILN_ERR_NOT_FOUND;
        style = r.style;
        unit_pixels = r.unit_pixels;
    } else {
        if (id == KILN_TEXT_STYLE_NONE || id >= textstyle::kStyleCount) return KILN_ERR_NOT_FOUND;
        style = style_text(id);
        if (!style.available) return KILN_ERR_NOT_FOUND;
    }
    if (d) note_text(text, len);
    KilnUiStatus viewport{};
    viewport.size = sizeof viewport;
    vk_status(&viewport);
    // the style's face; a missing italic falls back to its upright face, a missing bold to regular
    bool pushed = style_push_font(textstyle::face_of(style));
    if (!pushed && style.italic) pushed = style_push_font(style.bold ? KILN_UI_FONT_GAME_BOLD : KILN_UI_FONT_GAME);
    if (!pushed && style.bold) pushed = style_push_font(KILN_UI_FONT_GAME);
    ImFont* font = ImGui::GetFont();
    textstyle::Input input{x, y, size_units, static_cast<float>(viewport.width), static_cast<float>(viewport.height),
                           ImGui::GetFontSize(), flags};
    // every style is sized by the em, as the game sizes its text (font_metrics.h); ImGui sizes by the font's height. Kiln's
    // styles use kiln.ui.theme's UI scale, the game's styles min(width / 1920, height / 1080)
    const float base = unit_pixels > 0 ? unit_pixels : std::min(viewport.width / 1920.0f, viewport.height / 1080.0f);
    input.unit_pixels = base > 0 ? base * font_em(font) : 0;
    const auto plan = textstyle::build(id, style, input, {text, len}, [&](uint32_t, float pixels, const char* glyph, size_t bytes) {
        const float bake = text_bake_pixels(pixels);
        return font->CalcTextSizeA(bake, FLT_MAX, 0.0f, glyph, glyph + bytes).x * (pixels / bake);
    });
    if (d) {
        for (size_t i = 0; i < plan.count; ++i) {
            const auto& pass = plan.passes[i];
            for (const auto& glyph : plan.glyphs) {
                const char* begin = plan.text.data() + glyph.at;
                styled_glyph(d, font, plan.pixels, ImVec2(pass.x + glyph.x, pass.y + glyph.y), col(pass.color), begin, glyph.bytes);
            }
            if (strike) strike_plan(d, font, plan, pass);
        }
    }
    if (w) *w = plan.width;
    if (h) *h = plan.height;
    if (pushed) ImGui::PopFont();
    return KILN_OK;
}

const void* render_table() { return &kTable; }

void render_owner_retired(KilnOwner owner) {
    wview::views_retire(owner);
    region::retire(owner);
    stages::retire(owner);
    {
        std::lock_guard lk(g_mu);
        if (std::erase_if(g_holders, [&](const Holder& x) { return owner && x.owner == owner; }))
            g_render_demand.store(demand_locked(), std::memory_order_relaxed);
    }
    mglow::clear_owner(owner);
    overlay::clear_owner(owner);
    mcolor::clear_owner(owner);
}
bool render_camera(krender::Camera* out) { return out && math_camera(out); }
void render_surface_demand(uint32_t surfaces) {
    std::lock_guard lk(g_mu);
    g_surfaces = surfaces;
    g_render_demand.store(demand_locked(), std::memory_order_relaxed);
}

}  // namespace kui
