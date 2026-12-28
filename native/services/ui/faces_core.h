// SPDX-License-Identifier: MIT
// kiln.render v7's world faces (0.2.0-dev.32.16), the pure core: argument checks, records and their owners, the limits
// and refusals, the ends (release, owner, world), the frame plan (view culling, the per-frame face budget, the draw
// order), the math the shaders mirror (clip position, back faces, reverse-Z depth to metres, the depth test, the depth
// texel of an overlay pixel), the depth tap's command and its checks of sigdb's layout, and the capability rows. No
// Vulkan call, no game memory and no OS call: the glue (faces.cpp, faces_depth.cpp) drives it from the overlay's frame and
// the C table, the host test (tests/faces_test.cpp) directly. Every Core function expects the caller's lock.
// The idea of compositing mod geometry against the game's scene depth follows GreeneyeDS' Town Portals (MIT,
// town-portals-enshrouded: its portal composite tests the portal against the scene's reverse-Z depth). No code or game
// value of it is used here.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <memory>
#include <unordered_map>
#include <vector>
#ifndef VK_NO_PROTOTYPES
#define VK_NO_PROTOTYPES
#endif
#include <vulkan/vulkan.h>
#include "render_math.h"
#include "services/kiln_caps.h"
#include "services/kiln_render.h"

namespace kfaces {

inline constexpr uint32_t kBatchFaces = 131072;
inline constexpr uint32_t kOwnerBatches = 64, kTotalBatches = 512;
inline constexpr uint64_t kOwnerFaces = 262144, kTotalFaces = 524288;
inline constexpr uint32_t kFrameFaces = 131072;  // faces per overlay frame, all batches
inline constexpr size_t kEndedKept = 256;        // ended records an owner keeps answering until faces_clear (oldest go)
inline constexpr float kMaxSpan = 65536.0f;      // a face coordinate's reach from its batch's origin (float precision)
inline constexpr double kMaxOrigin = 1e9;
inline constexpr uint32_t kKnownFlags = KILN_RENDER_FACES_HIDDEN | KILN_RENDER_FACES_CULL_BACK | KILN_RENDER_FACES_RINGS;
inline constexpr float kMaxRingWidth = 256.0f;  // pixels

inline void copy_text(char* out, size_t cap, const char* text) {
    const size_t n = text ? strnlen(text, cap - 1) : 0;
    if (n) std::memcpy(out, text, n);
    out[n] = 0;
}

// ---- arguments ---------------------------------------------------------------------------------------------------

struct Options {
    uint32_t flags = 0;
    double origin[3] = {0, 0, 0};
    uint32_t depth_mode = KILN_RENDER_DEPTH_TESTED;
    float occluded_alpha = 0, depth_bias = 0, depth_bias_rel = 0;
    int32_t priority = 0;
    bool rings() const { return (flags & KILN_RENDER_FACES_RINGS) != 0; }
};

inline bool in_range(float v, float lo, float hi) { return std::isfinite(v) && v >= lo && v <= hi; }

inline KilnResult read_options(const KilnRenderFaceBatch* in, Options* out) {
    if (!in || !out || in->size < sizeof(KilnRenderFaceBatch)) return KILN_ERR_INVALID_ARGUMENT;
    if (in->flags & ~kKnownFlags) return KILN_ERR_INVALID_ARGUMENT;
    if (in->depth_mode > KILN_RENDER_DEPTH_PLAIN) return KILN_ERR_INVALID_ARGUMENT;
    if (!in_range(in->occluded_alpha, 0.0f, 1.0f) || !in_range(in->depth_bias, 0.0f, 1000.0f) ||
        !in_range(in->depth_bias_rel, 0.0f, 1.0f))
        return KILN_ERR_INVALID_ARGUMENT;
    if ((in->flags & KILN_RENDER_FACES_RINGS) &&  // a ring is where the scene is: no test to skip, no side, nothing behind it
        ((in->flags & KILN_RENDER_FACES_CULL_BACK) || in->depth_mode != KILN_RENDER_DEPTH_TESTED || in->occluded_alpha != 0.0f ||
         in->depth_bias != 0.0f || in->depth_bias_rel != 0.0f))
        return KILN_ERR_INVALID_ARGUMENT;
    for (double o : in->origin)
        if (!std::isfinite(o) || std::fabs(o) > kMaxOrigin) return KILN_ERR_INVALID_ARGUMENT;
    for (uint32_t r : in->reserved)
        if (r) return KILN_ERR_INVALID_ARGUMENT;
    Options o;
    o.flags = in->flags;
    std::memcpy(o.origin, in->origin, sizeof o.origin);
    o.depth_mode = in->depth_mode;
    o.occluded_alpha = in->occluded_alpha;
    o.depth_bias = in->depth_bias;
    o.depth_bias_rel = in->depth_bias_rel;
    o.priority = in->priority;
    *out = o;
    return KILN_OK;
}

inline bool valid_faces(const KilnRenderFace* f, uint32_t n) {
    if (n > kBatchFaces || (n && !f)) return false;
    for (uint32_t i = 0; i < n; ++i) {
        const float* v[3] = {f[i].corner, f[i].edge_u, f[i].edge_v};
        for (const float* p : v)
            for (int k = 0; k < 3; ++k)
                if (!in_range(p[k], -kMaxSpan, kMaxSpan)) return false;
    }
    return true;
}

// A ring batch's records: KilnRenderRing in the faces' place (the same size, so the same array and GPU buffer).
inline KilnRenderRing ring_of(const KilnRenderFace& f) {
    KilnRenderRing r;
    std::memcpy(&r, &f, sizeof r);
    return r;
}
inline bool valid_rings(const KilnRenderFace* f, uint32_t n) {
    if (n > kBatchFaces || (n && !f)) return false;
    for (uint32_t i = 0; i < n; ++i) {
        const KilnRenderRing r = ring_of(f[i]);
        for (float c : r.center)
            if (!in_range(c, -kMaxSpan, kMaxSpan)) return false;
        if (!in_range(r.radius, 0.0f, kMaxSpan) || r.radius <= 0.0f || !in_range(r.width, 0.0f, kMaxRingWidth) || !in_range(r.fill, 0.0f, 1.0f))
            return false;
        for (uint32_t v : r.reserved)
            if (v) return false;
    }
    return true;
}
inline bool valid_records(const KilnRenderFace* f, uint32_t n, bool rings) { return rings ? valid_rings(f, n) : valid_faces(f, n); }

// Over every corner of every face (corner, + u, + v, + u + v), relative to the origin.
struct Bounds {
    float lo[3] = {0, 0, 0}, hi[3] = {0, 0, 0};
    bool any = false;
};
inline Bounds bounds_of(const KilnRenderFace* f, uint32_t n) {
    Bounds b;
    if (!f) return b;
    for (uint32_t i = 0; i < n; ++i)
        for (int c = 0; c < 4; ++c) {
            for (int k = 0; k < 3; ++k) {
                const float v = f[i].corner[k] + ((c & 1) ? f[i].edge_u[k] : 0.0f) + ((c & 2) ? f[i].edge_v[k] : 0.0f);
                if (!b.any || v < b.lo[k]) b.lo[k] = v;
                if (!b.any || v > b.hi[k]) b.hi[k] = v;
            }
            b.any = true;
        }
    return b;
}

// Over every ring's ball.
inline Bounds ring_bounds_of(const KilnRenderFace* f, uint32_t n) {
    Bounds b;
    if (!f) return b;
    for (uint32_t i = 0; i < n; ++i) {
        const KilnRenderRing r = ring_of(f[i]);
        for (int k = 0; k < 3; ++k) {
            const float lo = r.center[k] - r.radius, hi = r.center[k] + r.radius;
            if (!b.any || lo < b.lo[k]) b.lo[k] = lo;
            if (!b.any || hi > b.hi[k]) b.hi[k] = hi;
        }
        b.any = true;
    }
    return b;
}

// ---- the math the shaders mirror (faces.vert / faces.frag) --------------------------------------------------------

// A batch's view: world -> camera space as a matrix (rows) on the face's position relative to the camera.
struct View {
    float row[3][3];
    float rel[3];    // the batch's origin minus the camera position (computed in double)
    float sx, sy;    // 1 / (tan(fov/2) * aspect), 1 / tan(fov/2)
    float near_plane;
};
inline View view_of(const krender::Camera& c, float width, float height, const double origin[3]) {
    View v{};
    const float inv[4] = {-c.rot[0], -c.rot[1], -c.rot[2], c.rot[3]};
    for (int j = 0; j < 3; ++j) {
        const double e[3] = {j == 0 ? 1.0 : 0.0, j == 1 ? 1.0 : 0.0, j == 2 ? 1.0 : 0.0};
        double col[3];
        krender::quat_rotate(inv, e, col);
        for (int i = 0; i < 3; ++i) v.row[i][j] = static_cast<float>(col[i]);
    }
    for (int k = 0; k < 3; ++k) v.rel[k] = static_cast<float>(origin[k] - c.pos[k]);
    const double t = std::tan(static_cast<double>(c.fov_y) * 0.5);
    const double aspect = height > 0 ? static_cast<double>(width) / height : 16.0 / 9.0;
    v.sx = static_cast<float>(1.0 / (t * aspect));
    v.sy = static_cast<float>(1.0 / t);
    v.near_plane = c.near_plane;
    return v;
}
// Vulkan clip space: x right, y down, z = distance - near (clipped at the near plane only), w = the camera-space distance.
inline void to_clip(const View& v, const float p_rel_origin[3], float clip[4]) {
    const float p[3] = {v.rel[0] + p_rel_origin[0], v.rel[1] + p_rel_origin[1], v.rel[2] + p_rel_origin[2]};
    float c[3];
    for (int i = 0; i < 3; ++i) c[i] = v.row[i][0] * p[0] + v.row[i][1] * p[1] + v.row[i][2] * p[2];
    clip[0] = c[0] * v.sx;
    clip[1] = -c[1] * v.sy;
    clip[2] = c[2] - v.near_plane;
    clip[3] = c[2];
}

// The front is the side cross(u, v) points to. at: a point of the face relative to the camera (world axes).
inline bool front_facing(const float at[3], const float u[3], const float v[3]) {
    const float n[3] = {u[1] * v[2] - u[2] * v[1], u[2] * v[0] - u[0] * v[2], u[0] * v[1] - u[1] * v[0]};
    return n[0] * at[0] + n[1] * at[1] + n[2] * at[2] < 0.0f;
}

// The box [lo, hi] around `origin` (world) is at least partly inside the camera's view volume (no far plane): false only
// when all 8 corners are outside one of its planes.
inline bool box_in_view(const krender::Camera& c, double aspect, const double origin[3], const float lo[3], const float hi[3]) {
    const double t = std::tan(static_cast<double>(c.fov_y) * 0.5);
    const double tx = t * aspect;
    int out_near = 0, out_left = 0, out_right = 0, out_down = 0, out_up = 0;
    for (int i = 0; i < 8; ++i) {
        const double w[3] = {origin[0] + ((i & 1) ? hi[0] : lo[0]), origin[1] + ((i & 2) ? hi[1] : lo[1]),
                             origin[2] + ((i & 4) ? hi[2] : lo[2])};
        double v[3];
        krender::to_camera(c, w, v);
        out_near += v[2] <= c.near_plane;
        out_left += v[0] < -v[2] * tx;
        out_right += v[0] > v[2] * tx;
        out_down += v[1] < -v[2] * t;
        out_up += v[1] > v[2] * t;
    }
    return out_near < 8 && out_left < 8 && out_right < 8 && out_down < 8 && out_up < 8;
}

// The game's depth is reverse Z with finite planes (1 at the near plane, 0 at the far one and for the sky): metres along
// the view axis (the game's FSR 3 port takes the min and max of the two planes, as here). The sky: infinity.
inline float linear_depth(float d, float plane_a, float plane_b) {
    const float n = std::min(plane_a, plane_b), f = std::max(plane_a, plane_b);
    if (!(d > 0.0f)) return INFINITY;
    return n * f / (n + d * (f - n));
}
inline bool covered(float face_z, float scene_z, float bias, float bias_rel) { return face_z > scene_z + bias + bias_rel * face_z; }
inline float face_alpha(float alpha, bool is_covered, float occluded_alpha) { return is_covered ? alpha * occluded_alpha : alpha; }
// The texel of the render-size depth copy under the overlay's pixel centre (px, py) on a sw x sh swapchain image.
inline void depth_texel(float px, float py, uint32_t sw, uint32_t sh, uint32_t rw, uint32_t rh, uint32_t* tx, uint32_t* ty) {
    const float fx = std::floor(px * static_cast<float>(rw) / static_cast<float>(sw));
    const float fy = std::floor(py * static_cast<float>(rh) / static_cast<float>(sh));
    *tx = static_cast<uint32_t>(std::clamp(fx, 0.0f, static_cast<float>(rw - 1)));
    *ty = static_cast<uint32_t>(std::clamp(fy, 0.0f, static_cast<float>(rh - 1)));
}
// Validates sub-pixel render jitter (render pixels, Halton in [-0.5, +0.5]). Unknown, non-finite or |J| > 0.5 -> (0, 0).
inline void sanitize_jitter(float jx, float jy, float* out_x, float* out_y) {
    if (std::isfinite(jx) && std::isfinite(jy) && std::fabs(jx) <= 0.5f && std::fabs(jy) <= 0.5f) {
        *out_x = jx;
        *out_y = jy;
    } else {
        *out_x = 0.0f;
        *out_y = 0.0f;
    }
}
// Packs jitter in [-0.5, +0.5] into GLSL snorm2x16 scaled by 2 (shader decodes `0.5 * unpackSnorm2x16(p.jitter)`).
inline uint32_t pack_jitter(float jx, float jy) {
    sanitize_jitter(jx, jy, &jx, &jy);
    const auto enc = [](float v) -> uint16_t {
        const long q = std::lround(static_cast<double>(v) * 2.0 * 32767.0);
        return static_cast<uint16_t>(static_cast<int16_t>(std::clamp(q, -32767L, 32767L)));
    };
    return uint32_t{enc(jx)} | (uint32_t{enc(jy)} << 16);
}
inline void unpack_jitter(uint32_t packed, float* out_x, float* out_y) {
    const auto dec = [](uint16_t bits) -> float {
        const int16_t s = static_cast<int16_t>(bits);
        return 0.5f * std::clamp(static_cast<float>(s) / 32767.0f, -1.0f, 1.0f);
    };
    *out_x = dec(static_cast<uint16_t>(packed & 0xFFFFu));
    *out_y = dec(static_cast<uint16_t>(packed >> 16));
}
inline float face_alpha_cov(float alpha, float cov, float occluded_alpha) {
    return alpha * (1.0f + (occluded_alpha - 1.0f) * std::clamp(cov, 0.0f, 1.0f));
}
// Covered share (0: free, 1: covered) of an overlay fragment at (px, py) on sw x sh against a rw x rh reverse-Z depth
// copy captured with sub-pixel jitter (jx, jy). Mirrors faces.frag / scene_surface.frag:
//  - Compensate the game's projection jitter (+2*jx/W, -2*jy/H -> +jx, +jy in top-down render texels): v = u + J.
//  - Gather the 4x4 render texels {bx-1..bx+2} x {by-1..by+2} around b = floor(v - 0.5), clamped to the depth bounds.
//  - Extrapolate the surface's own inverse depth 1/z linearly to each texel's unjittered coordinate (clamped to
//    the scene planes or the centre depth when outside them) and test each texel individually against scene depth.
//  - Weigh the 16 binary results with the separable 4x4 soft-end box (Box(3)*Box(1): weights [(1-f)/3, 1/3, 1/3, f/3]).
inline float depth_coverage(const float* depth, uint32_t rw, uint32_t rh, float px, float py, uint32_t sw, uint32_t sh,
                            float jx, float jy, float inv_z, float d_inv_z_dx, float d_inv_z_dy,
                            float plane_a, float plane_b, float bias, float bias_rel) {
    if (!depth || !rw || !rh || !sw || !sh || !(inv_z > 0.0f) || !std::isfinite(inv_z)) return 0.0f;
    sanitize_jitter(jx, jy, &jx, &jy);
    const float sx = static_cast<float>(rw) / static_cast<float>(sw);
    const float sy = static_cast<float>(rh) / static_cast<float>(sh);
    const float vx = px * sx + jx;
    const float vy = py * sy + jy;
    const int bx = static_cast<int>(std::floor(vx - 0.5f));
    const int by = static_cast<int>(std::floor(vy - 0.5f));
    const float fx = vx - 0.5f - static_cast<float>(bx);
    const float fy = vy - 0.5f - static_cast<float>(by);
    const float gx = std::isfinite(d_inv_z_dx) ? d_inv_z_dx / sx : 0.0f;
    const float gy = std::isfinite(d_inv_z_dy) ? d_inv_z_dy / sy : 0.0f;
    const float n = std::min(plane_a, plane_b), f = std::max(plane_a, plane_b);
    const float inv_lo = std::min(inv_z, 1.0f / f), inv_hi = std::max(inv_z, 1.0f / n);
    const int max_x = static_cast<int>(rw) - 1, max_y = static_cast<int>(rh) - 1;

    float rows[4] = {};
    int total = 0;
    for (int iy = 0; iy < 4; ++iy) {
        const int ty = std::clamp(by - 1 + iy, 0, max_y);
        const float du_y = static_cast<float>(ty) + 0.5f - vy;
        float h[4];
        for (int ix = 0; ix < 4; ++ix) {
            const int tx = std::clamp(bx - 1 + ix, 0, max_x);
            const float d = depth[size_t{static_cast<size_t>(ty)} * rw + static_cast<size_t>(tx)];
            bool hit = false;
            if (d > 0.0f) {
                const float du_x = static_cast<float>(tx) + 0.5f - vx;
                const float inv_zt = std::clamp(inv_z + gx * du_x + gy * du_y, inv_lo, inv_hi);
                const float zt = 1.0f / inv_zt;
                const float zs = n * f / (n + d * (f - n));
                hit = zt > zs + bias + bias_rel * zt;
            }
            h[ix] = hit ? 1.0f : 0.0f;
            total += hit ? 1 : 0;
        }
        rows[iy] = ((1.0f - fx) * h[0] + fx * h[3]) + (h[1] + h[2]);
    }
    if (total <= 0) return 0.0f;
    if (total >= 16) return 1.0f;
    const float sum = ((1.0f - fy) * rows[0] + fy * rows[3]) + (rows[1] + rows[2]);
    return std::clamp(sum * (1.0f / 9.0f), 0.0f, 1.0f);
}

// ---- the depth tap (faces_depth.cpp) -------------------------------------------------------------------------------

// What sigdb gives for the tap (feature ui.world_faces.depth): the upscaler inputs, the FSR branch's input use, the
// barrier flush mask, the command chunk and header, the texture object. Checked before anything is hooked.
struct TapLayout {
    int64_t in_depth = -1, in_render = -1, in_near = -1, in_far = -1;
    int64_t input_kind = -1, input_use = 0;
    uint64_t flush_mask = 0;
    int64_t chunk_write = -1, chunk_end = -1, chunk_count = -1, type_at = -1, cmd_last = -1;
    int64_t writer = -1, chunk = -1;
    int64_t tex_view = -1, tex_width = -1, tex_height = -1, tex_format = -1;
    // world captures (render.capture_world, 0.2.0-dev.33.x): the colour input's handle (-1: not read; the depth part
    // works without it)
    int64_t in_color = -1;
    int64_t color_kind = -1, color_use = 0;  // the FSR 3 branch's DeclareUse of it (client.d/scene-capture.json)
    // kept game pictures (render.scene_picture, 1.0): the FSR 3 branch's DeclareUse of the image its compute pass writes,
    // and the exposure the colour was made with
    int64_t output_kind = -1, output_use = 0, in_exposure = -1;
};
inline constexpr uint8_t kTapType = 0xF1;  // kiln-game-value: not a game value: Kiln's own command type, above upscale/client.cmd.last (checked)
inline constexpr uint32_t kTapBytes = 32;  // kiln-game-value: not a game value: Kiln's own command's size
inline constexpr size_t kTapHeader = 8;    // kiln-game-value: sigdb upscale/client.cmd.type_at (the game's header: u16 size at 0, the type inside; checked below)
inline constexpr size_t kInMax = 0x100;    // kiln-game-value: not a game value: how far Kiln reads into the upscaler inputs at most
inline constexpr uint64_t kTapMagic = 0x3145434146444B4CULL;  // "LKDFACE1" in memory order (Kiln's, not the swap's)

inline constexpr size_t kInJitterBytes = 2 * sizeof(float) + 1;  // kiln-game-value: sigdb upscale/client.DlssFlushCall (jitter pair followed by its presence byte)

// How many bytes of the upscaler inputs the tap reads (each field's end).
inline size_t inputs_read(const TapLayout& l) {
    const int64_t ends[] = {static_cast<int64_t>(kInJitterBytes), l.in_depth + 16, l.in_render + 8, l.in_near + 4, l.in_far + 4,
                            l.in_color >= 0 ? l.in_color + 16 : 0, l.in_exposure >= 0 ? l.in_exposure + 4 : 0};
    return static_cast<size_t>(*std::max_element(std::begin(ends), std::end(ends)));
}
inline bool small_offset(int64_t v, int64_t max) { return v >= 0 && v <= max; }

inline bool tap_layout_ok(const TapLayout& l, char (&why)[160]) {
    why[0] = 0;
    if (l.cmd_last < 0 || l.cmd_last >= kTapType) {
        std::snprintf(why, sizeof why, "the game's render command types reach 0x%llx: Kiln's command type 0x%x is not above them",
                      static_cast<unsigned long long>(l.cmd_last), kTapType);
        return false;
    }
    if (l.type_at < 2 || static_cast<size_t>(l.type_at) >= kTapHeader) {
        std::snprintf(why, sizeof why, "the render command's type byte is at +%lld, outside the 8-byte header Kiln writes",
                      static_cast<long long>(l.type_at));
        return false;
    }
    const int64_t in_fields[] = {l.in_depth, l.in_render, l.in_near, l.in_far};
    for (int64_t f : in_fields)
        if (f < 0) return std::snprintf(why, sizeof why, "an upscaler input offset is missing"), false;
    if (inputs_read(l) > kInMax) return std::snprintf(why, sizeof why, "an upscaler input lies past the 0x%zx bytes Kiln reads", kInMax), false;
    const int64_t chunk_fields[] = {l.chunk_write, l.chunk_end, l.chunk_count};
    for (int64_t f : chunk_fields)
        if (f < 8 || f > 0x40 || (f & 7)) return std::snprintf(why, sizeof why, "the command chunk's fields are not where Kiln expects them"), false;
    if (l.chunk_write == l.chunk_end || l.chunk_write == l.chunk_count || l.chunk_end == l.chunk_count)
        return std::snprintf(why, sizeof why, "the command chunk's fields overlap"), false;
    if (!small_offset(l.writer, 0x400) || !small_offset(l.chunk, 0x400) || !small_offset(l.tex_view, 0x400) ||
        !small_offset(l.tex_width, 0x400) || !small_offset(l.tex_height, 0x400) || !small_offset(l.tex_format, 0x400))
        return std::snprintf(why, sizeof why, "a pass context or texture offset is missing or out of range"), false;
    if (l.input_kind < 0 || l.input_kind > 0xFF || l.input_use <= 0 || !l.flush_mask)
        return std::snprintf(why, sizeof why, "the FSR branch's input use or the barrier mask is missing"), false;
    return true;
}

// The colour input's place, checked on top of tap_layout_ok (world captures only): a 16-byte handle within what Kiln
// reads, 8-aligned, apart from the depth's handle and the render size and planes.
inline bool world_layout_ok(const TapLayout& l, char (&why)[160]) {
    why[0] = 0;
    if (l.in_color < 0 || (l.in_color & 7) || l.in_color + 16 > static_cast<int64_t>(kInMax))
        return std::snprintf(why, sizeof why, "the upscaler's colour input offset is missing or out of range"), false;
    const auto apart = [&](int64_t at, int64_t n) { return l.in_color + 16 <= at || at + n <= l.in_color; };
    if (!apart(l.in_depth, 16) || !apart(l.in_render, 8) || !apart(l.in_near, 4) || !apart(l.in_far, 4))
        return std::snprintf(why, sizeof why, "the upscaler's colour input overlaps its depth, render size or planes"), false;
    if (l.color_kind < 0 || l.color_kind > 0xFF || l.color_use <= 0)
        return std::snprintf(why, sizeof why, "the FSR branch's use of the colour input is missing"), false;
    return true;
}

// What a kept game picture needs on top of world_layout_ok: how the game declares an image a compute pass writes.
inline bool picture_layout_ok(const TapLayout& l) {
    return l.output_kind >= 0 && l.output_kind <= 0xFF && l.output_use > 0 && l.output_kind != l.color_kind &&
           l.output_use != l.color_use && l.in_exposure >= 0 && !(l.in_exposure & 3) &&
           l.in_exposure + 4 <= static_cast<int64_t>(kInMax) && (l.in_exposure + 4 <= l.in_color || l.in_exposure >= l.in_color + 16);
}

struct Tap {
    uint32_t seq = 0, slot = 0;
};
inline void make_tap(const TapLayout& l, uint32_t seq, uint32_t slot, uint8_t (&out)[kTapBytes]) {
    std::memset(out, 0, sizeof out);
    const uint16_t size = static_cast<uint16_t>(kTapBytes);
    std::memcpy(out, &size, sizeof size);
    out[l.type_at] = kTapType;
    const uint64_t magic = kTapMagic, ids = (static_cast<uint64_t>(seq) << 32) | slot, check = kTapMagic ^ ids;
    std::memcpy(out + kTapHeader, &magic, sizeof magic);
    std::memcpy(out + kTapHeader + sizeof magic, &ids, sizeof ids);
    std::memcpy(out + kTapHeader + 2 * sizeof magic, &check, sizeof check);
}
inline bool read_tap(const TapLayout& l, const uint8_t* cmd, Tap* out) {
    if (!cmd || cmd[l.type_at] != kTapType) return false;
    uint16_t size = 0;
    uint64_t magic = 0, ids = 0, check = 0;
    std::memcpy(&size, cmd, sizeof size);
    std::memcpy(&magic, cmd + kTapHeader, sizeof magic);
    std::memcpy(&ids, cmd + kTapHeader + sizeof magic, sizeof ids);
    std::memcpy(&check, cmd + kTapHeader + 2 * sizeof magic, sizeof check);
    if (size != kTapBytes || magic != kTapMagic || check != (kTapMagic ^ ids)) return false;
    out->seq = static_cast<uint32_t>(ids >> 32);
    out->slot = static_cast<uint32_t>(ids & 0xFFFFFFFFu);
    return true;
}
inline bool tap_room(uintptr_t write, uintptr_t end) { return end >= write && end - write >= kTapBytes; }

// The pass's upscaler state byte: 0 = no upscaler pass this frame (anti-aliasing without upscaling): the game declares
// no use of the depth there, so the tap does nothing.
inline bool upscaler_on(uint8_t state) { return state != 0; }

// One frame's depth: the render size (the depth texture's used part), the planes, the texture's size and format, and
// the frame's validated sub-pixel render jitter (render pixels in [-0.5, +0.5], else 0).
struct DepthFrame {
    uint32_t render_w = 0, render_h = 0, tex_w = 0, tex_h = 0;
    float near_plane = 0, far_plane = 0;
    float jitter_x = 0, jitter_y = 0;
};
inline bool depth_frame(uint32_t rw, uint32_t rh, float plane_a, float plane_b, uint32_t tw, uint32_t th, uint32_t format, DepthFrame* out,
                        float jx = 0.0f, float jy = 0.0f) {
    if (!rw || !rh || rw > tw || rh > th || tw > 16384 || th > 16384) return false;
    if (!std::isfinite(plane_a) || !std::isfinite(plane_b) || plane_a <= 0 || plane_b <= 0 || plane_a == plane_b) return false;
    if (format != VK_FORMAT_R32_SFLOAT) return false;  // D32 on the first frame after a set-up (B0): that frame is skipped
    out->render_w = rw;
    out->render_h = rh;
    out->tex_w = tw;
    out->tex_h = th;
    out->near_plane = std::min(plane_a, plane_b);
    out->far_plane = std::max(plane_a, plane_b);
    sanitize_jitter(jx, jy, &out->jitter_x, &out->jitter_y);
    return true;
}

// ---- the overlay and the capability rows --------------------------------------------------------------------------

struct Backend {
    bool client = true;    // a game client process
    uint32_t overlay = 0;  // kui::vk::overlay_vk_state: 0 not drawing yet, 1 drawing with Vulkan, 2 off
    char overlay_why[160] = "";
};
inline uint32_t backend_refusal(const Backend& b, char (&why)[128]) {
    why[0] = 0;
    if (!b.client) {
        copy_text(why, sizeof why, "world faces exist only in a game client");
        return KILN_RENDER_FACES_NO_BACKEND;
    }
    if (b.overlay == 2) {
        std::snprintf(why, sizeof why, "Kiln's overlay does not draw in this session: %.78s", *b.overlay_why ? b.overlay_why : "its drawing is off");
        return KILN_RENDER_FACES_OVERLAY_OFF;
    }
    return KILN_RENDER_FACES_OK;
}

struct CapRow {
    uint32_t state = KILN_CAP_UNAVAILABLE, reason = KILN_CAP_REASON_SERVICE_MISSING;
    char text[192] = "";
};
// ui.world_faces: side, then the overlay's drawing.
inline CapRow capability_row(const Backend& b) {
    CapRow r;
    char why[128];
    switch (backend_refusal(b, why)) {
        case KILN_RENDER_FACES_OK:
            if (b.overlay != 1) {
                r.state = KILN_CAP_PENDING;
                r.reason = KILN_CAP_REASON_SESSION;
                copy_text(r.text, sizeof r.text, "waiting for Kiln's overlay to start drawing with Vulkan on the game's device");
            } else {
                r.state = KILN_CAP_AVAILABLE;
                r.reason = KILN_CAP_REASON_NONE;
            }
            return r;
        case KILN_RENDER_FACES_NO_BACKEND: r.reason = KILN_CAP_REASON_WRONG_SIDE; break;
        default: r.reason = KILN_CAP_REASON_FAULTED; break;
    }
    r.state = KILN_CAP_UNAVAILABLE;
    copy_text(r.text, sizeof r.text, why);
    return r;
}

// What the depth tap knows (faces_depth.cpp).
struct DepthState {
    bool feature = false;      // sigdb feature ui.world_faces.depth
    bool layout_ok = true;     // tap_layout_ok
    bool hook_failed = false;  // a link could not be installed
    bool faulted = false;      // a fault inside the tap: it stopped
    char why[160] = "";
};
// ui.world_faces.depth (the sigdb feature's name: the core reports the sigdb part, this the service's). Never pending: a
// name sigdb declares is static.
inline CapRow depth_row(const Backend& b, const DepthState& s) {
    CapRow r;
    r.state = KILN_CAP_UNAVAILABLE;
    if (!b.client) {
        r.reason = KILN_CAP_REASON_WRONG_SIDE;
        copy_text(r.text, sizeof r.text, "the scene depth is read only in a game client");
    } else if (!s.feature) {
        r.reason = KILN_CAP_REASON_SYMBOL_MISSING;
        copy_text(r.text, sizeof r.text, "sigdb feature ui.world_faces.depth is off on this game build: faces are drawn untested (depth_mode)");
    } else if (!s.layout_ok) {
        r.reason = KILN_CAP_REASON_SYMBOL_MISSING;
        std::snprintf(r.text, sizeof r.text, "the depth tap's layout check failed: %.150s", s.why);
    } else if (s.hook_failed || s.faulted) {
        r.reason = KILN_CAP_REASON_FAULTED;
        copy_text(r.text, sizeof r.text, *s.why ? s.why : "the depth tap stopped");
    } else if (b.overlay == 2) {
        r.reason = KILN_CAP_REASON_FAULTED;
        std::snprintf(r.text, sizeof r.text, "Kiln's overlay does not draw in this session: %.100s", *b.overlay_why ? b.overlay_why : "its drawing is off");
    } else {
        r.state = KILN_CAP_AVAILABLE;
        r.reason = KILN_CAP_REASON_NONE;
    }
    return r;
}

// Why an overlay frame has no scene depth, in words. objects: Kiln's Vulkan objects are there; skip: what the tap last said.
inline void no_depth_why(bool objects, const DepthState& s, const char* skip, char (&out)[128]) {
    copy_text(out, sizeof out,
              !s.feature                      ? "sigdb feature ui.world_faces.depth is off on this game build"
              : !s.layout_ok || s.hook_failed || s.faulted ? (*s.why ? s.why : "the depth tap stopped")
              : !objects                      ? "world faces have no Vulkan objects on the game's device"
              : skip && *skip                 ? skip
                                              : "no copy of the scene depth from the last two frames (just asked for, or the game drew no world)");
}

// ---- batches -------------------------------------------------------------------------------------------------------

// A batch's faces: immutable once made (faces_set makes a new one), shared with the frame that draws them.
struct FaceData {
    std::vector<KilnRenderFace> faces;
    Bounds bounds;
    uint64_t id = 0;  // unique per set: the GPU buffer cache's key
};

struct Batch {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    uint32_t session = 0;
    uint64_t seq = 0;  // creation order
    uint32_t state = KILN_RENDER_FACES_LIVE, reason = KILN_RENDER_FACES_OK, refusal = KILN_RENDER_FACES_OK;
    Options opt;
    std::shared_ptr<const FaceData> data;
    uint32_t version = 0;
    uint32_t drawn = 0, why_not = KILN_RENDER_FACES_SHOWN_WAITING, tested = 0;
    uint64_t frame = 0;
    uint64_t ended = 0;  // order of ending (0: live)
    char detail[128] = "";
    bool live() const { return state == KILN_RENDER_FACES_LIVE; }
    uint32_t count() const { return data ? static_cast<uint32_t>(data->faces.size()) : 0; }
    bool drawable() const { return live() && !(opt.flags & KILN_RENDER_FACES_HIDDEN) && count(); }
};

struct FrameIn {
    bool camera = false;
    krender::Camera cam{};
    float width = 0, height = 0;
    bool depth = false;  // this frame's scene depth is there
    uint32_t budget = kFrameFaces;
};
struct Draw {
    KilnHandle handle = 0;
    std::shared_ptr<const FaceData> data;
    Options opt;
    uint32_t count = 0;  // the first `count` faces
    bool test = false;   // tested against the depth
};
struct Result {
    KilnHandle handle = 0;
    uint32_t drawn = 0, why_not = KILN_RENDER_FACES_SHOWN_ALL;
    bool tested = false;
};
struct Plan {
    std::vector<Draw> draws;  // in drawing order (the highest priority last)
    std::vector<Result> results;
    uint32_t faces = 0;
};
struct Counts {
    uint32_t batches = 0;
    uint64_t faces = 0;
};

class Core {
public:
    KilnResult create(KilnHandle handle, KilnOwner owner, const Options& o, const KilnRenderFace* f, uint32_t n, uint32_t session,
                      const Backend& b, KilnHandle* out) {
        if (out) *out = 0;
        if (!out || !handle || !valid_records(f, n, o.rings()) || b_.count(handle)) return KILN_ERR_INVALID_ARGUMENT;
        const uint32_t batches = owner_batches(owner);
        const uint64_t owned = owner_faces(owner);
        Batch& t = b_[handle];
        t.handle = handle;
        t.owner = owner;
        t.session = session;
        t.seq = ++seq_;
        t.opt = o;
        char why[128];
        const uint32_t refusal = backend_refusal(b, why);
        if (refusal != KILN_RENDER_FACES_OK) {
            finish(t, KILN_RENDER_FACES_UNAVAILABLE, refusal, why);
        } else if (batches >= kOwnerBatches) {
            finish(t, KILN_RENDER_FACES_FAILED, KILN_RENDER_FACES_OWNER_LIMIT, "the owner holds 64 live face batches already");
        } else if (counts_.batches >= kTotalBatches) {
            finish(t, KILN_RENDER_FACES_FAILED, KILN_RENDER_FACES_TOTAL_LIMIT, "512 live face batches exist");
        } else if (owned + n > kOwnerFaces || counts_.faces + n > kTotalFaces) {
            finish(t, KILN_RENDER_FACES_FAILED, KILN_RENDER_FACES_FACE_LIMIT, "over 262,144 faces for the owner or 524,288 in all");
        } else {
            t.data = make_data(f, n, o.rings());
            ++counts_.batches;
            counts_.faces += n;
        }
        *out = handle;
        return KILN_OK;
    }

    KilnResult set_faces(KilnHandle handle, const KilnRenderFace* f, uint32_t n) {
        Batch* t = find(handle);
        if (!t) return KILN_ERR_NOT_FOUND;
        if (!valid_records(f, n, t->opt.rings())) return KILN_ERR_INVALID_ARGUMENT;
        if (!t->live()) return KILN_ERR_UNAVAILABLE;
        const uint64_t old = t->count();
        if (owner_faces(t->owner) - old + n > kOwnerFaces || counts_.faces - old + n > kTotalFaces) {
            t->refusal = KILN_RENDER_FACES_FACE_LIMIT;
            return KILN_ERR_UNAVAILABLE;
        }
        t->data = make_data(f, n, t->opt.rings());
        counts_.faces = counts_.faces - old + n;
        t->refusal = KILN_RENDER_FACES_OK;
        ++t->version;
        return KILN_OK;
    }

    KilnResult set_options(KilnHandle handle, const Options& o) {
        Batch* t = find(handle);
        if (!t) return KILN_ERR_NOT_FOUND;
        if (!t->live()) return KILN_ERR_UNAVAILABLE;
        if (o.rings() != t->opt.rings()) return KILN_ERR_INVALID_ARGUMENT;  // its records are of the other kind
        t->opt = o;
        ++t->version;
        return KILN_OK;
    }

    KilnResult info(KilnHandle handle, KilnRenderFaceInfo* out) const {
        if (!out || out->size < sizeof(KilnRenderFaceInfo)) return KILN_ERR_INVALID_ARGUMENT;
        const auto it = b_.find(handle);
        if (it == b_.end()) return KILN_ERR_NOT_FOUND;
        const Batch& t = it->second;
        const uint32_t size = out->size;
        std::memset(out, 0, sizeof *out);
        out->size = size;
        out->state = t.state;
        out->reason = t.reason;
        out->refusal = t.refusal;
        out->faces = t.count();
        // hidden or empty shows at once: while no batch draws at all, no overlay frame comes by to say it
        const uint32_t still = !t.live() ? KILN_RENDER_FACES_SHOWN_ENDED
                               : (t.opt.flags & KILN_RENDER_FACES_HIDDEN) ? KILN_RENDER_FACES_SHOWN_HIDDEN
                               : !t.count() ? KILN_RENDER_FACES_SHOWN_EMPTY : KILN_RENDER_FACES_SHOWN_ALL;
        const bool draws = t.drawable();
        out->drawn = draws ? t.drawn : 0;
        out->why_not = draws ? t.why_not : still;
        out->tested = draws ? t.tested : 0;
        out->version = t.version;
        out->frame = t.frame;
        if (draws || !t.live()) copy_text(out->detail, sizeof out->detail, t.detail);  // (a ring's words are the last frame's)
        return KILN_OK;
    }

    KilnResult release(KilnHandle handle) {
        Batch* t = find(handle);
        if (!t) return KILN_ERR_NOT_FOUND;
        if (t->live()) end(*t, KILN_RENDER_FACES_RELEASED, "released");
        return KILN_OK;
    }
    // faces_clear: ends the owner's live batches and forgets every record of it.
    void clear(KilnOwner owner) {
        for (auto it = b_.begin(); it != b_.end();) {
            if (it->second.owner != owner) {
                ++it;
                continue;
            }
            if (it->second.live()) drop_counts(it->second);
            it = b_.erase(it);
        }
    }
    void owner_retired(KilnOwner owner) {
        for (auto& [h, t] : b_)
            if (t.owner == owner && t.live()) end(t, KILN_RENDER_FACES_OWNER, "its owner retired (the mod unloaded)");
    }
    // The client world `session` started (or stopped): a batch made with no world takes a starting one; one of another
    // world ends when one starts, one of a stopping world ends.
    void world(uint32_t session, bool started) {
        for (auto& [h, t] : b_) {
            if (!t.live()) continue;
            if (started && !t.session) t.session = session;
            else if (started ? t.session != session : t.session == session)
                end(t, KILN_RENDER_FACES_WORLD, "the client world it was made in ended (left the game, joined another)");
        }
    }

    // The frame plan: what each live batch does this frame, and the draws in their order.
    Plan plan(const FrameIn& in) const {
        Plan p;
        std::vector<const Batch*> take;
        const double aspect = in.height > 0 ? static_cast<double>(in.width) / in.height : 16.0 / 9.0;
        for (const auto& [h, t] : b_) {
            if (!t.live()) continue;
            Result r;
            r.handle = h;
            if (t.opt.flags & KILN_RENDER_FACES_HIDDEN) r.why_not = KILN_RENDER_FACES_SHOWN_HIDDEN;
            else if (!t.count()) r.why_not = KILN_RENDER_FACES_SHOWN_EMPTY;
            else if (!in.camera) r.why_not = KILN_RENDER_FACES_SHOWN_NO_CAMERA;
            else if (t.opt.depth_mode == KILN_RENDER_DEPTH_TESTED && !in.depth) r.why_not = KILN_RENDER_FACES_SHOWN_NO_DEPTH;
            else if (!box_in_view(in.cam, aspect, t.opt.origin, t.data->bounds.lo, t.data->bounds.hi)) r.why_not = KILN_RENDER_FACES_SHOWN_OUT_OF_VIEW;
            else take.push_back(&t);
            if (r.why_not != KILN_RENDER_FACES_SHOWN_ALL) p.results.push_back(r);
        }
        std::sort(take.begin(), take.end(), [](const Batch* a, const Batch* b) {
            return a->opt.priority != b->opt.priority ? a->opt.priority > b->opt.priority : a->seq < b->seq;
        });
        uint32_t left = in.budget;
        for (const Batch* t : take) {
            Result r;
            r.handle = t->handle;
            r.drawn = std::min(t->count(), left);
            left -= r.drawn;
            r.why_not = r.drawn < t->count() ? KILN_RENDER_FACES_SHOWN_BUDGET : KILN_RENDER_FACES_SHOWN_ALL;
            r.tested = in.depth && t->opt.depth_mode != KILN_RENDER_DEPTH_PLAIN && r.drawn;
            p.results.push_back(r);
            if (!r.drawn) continue;
            Draw d;
            d.handle = t->handle;
            d.data = t->data;
            d.opt = t->opt;
            d.count = r.drawn;
            d.test = r.tested;
            p.draws.push_back(std::move(d));
            p.faces += r.drawn;
        }
        std::reverse(p.draws.begin(), p.draws.end());
        return p;
    }
    // What the overlay frame `frame` did (the plan, minus what the GPU side could not draw: gpu_failed). no_depth: why it
    // had no scene depth (no_depth_why), for the rings that need it.
    void drawn(const Plan& p, uint64_t frame, const std::vector<KilnHandle>& gpu_failed = {}, const char* no_depth = "") {
        for (const Result& r : p.results) {
            Batch* t = find(r.handle);
            if (!t || !t->live()) continue;
            const bool failed = std::find(gpu_failed.begin(), gpu_failed.end(), r.handle) != gpu_failed.end();
            t->drawn = failed ? 0 : r.drawn;
            t->why_not = failed ? uint32_t{KILN_RENDER_FACES_SHOWN_GPU} : r.why_not;
            t->tested = failed ? 0 : r.tested;
            if (t->opt.rings())  // a ring has nothing to fall back to: say in words what it lacks
                copy_text(t->detail, sizeof t->detail,
                          failed ? "the buffer, shaders or pipeline for rings could not be made on the game's device"
                          : t->why_not == KILN_RENDER_FACES_SHOWN_NO_DEPTH ? (*no_depth ? no_depth : "no scene depth in this frame")
                          : t->why_not == KILN_RENDER_FACES_SHOWN_NO_CAMERA ? "the game had no camera in this frame"
                                                                           : "");
            if (t->drawn) t->frame = frame;
        }
    }

    Counts counts() const { return counts_; }
    // Batches that draw at each frame (the overlay has to draw frames for them).
    uint32_t demand() const {
        uint32_t n = 0;
        for (const auto& [h, t] : b_) n += t.drawable();
        return n;
    }
    // A batch that draws would test against the depth (the tap is installed for it).
    bool wants_depth() const {
        for (const auto& [h, t] : b_)
            if (t.drawable() && t.opt.depth_mode != KILN_RENDER_DEPTH_PLAIN) return true;
        return false;
    }
    const Batch* find_const(KilnHandle h) const {
        const auto it = b_.find(h);
        return it == b_.end() ? nullptr : &it->second;
    }

private:
    std::unordered_map<KilnHandle, Batch> b_;
    Counts counts_;
    uint64_t seq_ = 0, ended_seq_ = 0, data_seq_ = 0;

    Batch* find(KilnHandle h) {
        const auto it = b_.find(h);
        return it == b_.end() ? nullptr : &it->second;
    }
    std::shared_ptr<const FaceData> make_data(const KilnRenderFace* f, uint32_t n, bool rings) {
        auto d = std::make_shared<FaceData>();
        if (n) d->faces.assign(f, f + n);
        d->bounds = rings ? ring_bounds_of(d->faces.data(), n) : bounds_of(d->faces.data(), n);
        d->id = ++data_seq_;
        return d;
    }
    uint32_t owner_batches(KilnOwner owner) const {
        uint32_t n = 0;
        for (const auto& [h, t] : b_) n += t.owner == owner && t.live();
        return n;
    }
    uint64_t owner_faces(KilnOwner owner) const {
        uint64_t n = 0;
        for (const auto& [h, t] : b_)
            if (t.owner == owner && t.live()) n += t.count();
        return n;
    }
    void drop_counts(const Batch& t) {
        if (!t.data) return;
        --counts_.batches;
        counts_.faces -= t.count();
    }
    // A record that never went live (refused): it ends at once and is kept like an ended one.
    void finish(Batch& t, uint32_t state, uint32_t reason, const char* why) {
        t.state = state;
        t.reason = reason;
        t.why_not = KILN_RENDER_FACES_SHOWN_ENDED;
        t.ended = ++ended_seq_;
        copy_text(t.detail, sizeof t.detail, why);
        trim_ended(t.owner);
    }
    void end(Batch& t, uint32_t reason, const char* why) {
        drop_counts(t);
        t.data.reset();
        finish(t, KILN_RENDER_FACES_ENDED, reason, why);
    }
    void trim_ended(KilnOwner owner) {
        size_t n = 0;
        KilnHandle drop = 0;
        uint64_t oldest = UINT64_MAX;
        for (const auto& [h, t] : b_) {
            if (t.owner == owner && t.ended) {
                ++n;
                if (t.ended < oldest) oldest = t.ended, drop = h;
            }
        }
        if (n > kEndedKept && drop) b_.erase(drop);
    }
};

}  // namespace kfaces
