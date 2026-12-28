// SPDX-License-Identifier: MIT
// kiln.render's scene surfaces (0.2.0-dev.33.3; scene_surface.cpp, kiln_render.h "scene surfaces"): the pure part. The
// records (create, replace, release, the owner's and the world's end), the checks of a request, and each overlay frame's
// plan: which surfaces draw, their corners in clip space (world faces' math: faces_core.h view_of / to_clip), whether
// they are tested against the scene depth, and why the others are not drawn. No Vulkan call, no game memory.
#pragma once

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <map>
#include <vector>

#include "faces_core.h"
#include "render_texture.h"

namespace ksurf {

inline constexpr float kMaxSize = 65536.0f;  // a side's length, metres (float precision of the corners, as faces)
inline constexpr double kMaxCenter = 1e9;
inline constexpr size_t kEndedKept = 256;  // ended records an owner keeps answering surface_info (oldest go; surface_clear forgets)
inline constexpr uint32_t kKnownFlags = KILN_RENDER_SURFACE_HIDDEN | KILN_RENDER_SURFACE_LIGHT;

inline constexpr float kMaxLitTint = 16;   // a lit surface's colour multiplier (its brightness estimate dims it)

using kfaces::copy_text;

// A checked request: right and up made unit length.
struct Desc {
    uint32_t flags = 0;
    double center[3] = {};
    float right[3] = {1, 0, 0}, up[3] = {0, 1, 0};
    float width = 1, height = 1;
    KilnHandle texture = 0, light = 0;
    float tint[4] = {1, 1, 1, 1};
    float uv[4] = {1, 1, 0, 0};
    uint32_t depth_mode = KILN_RENDER_DEPTH_TESTED;
    float bias = 0, bias_rel = 0;
    int32_t priority = 0;
};

inline bool finite3(const float v[3]) { return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]); }
inline float length3(const float v[3]) { return std::sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]); }

// KILN_OK and `out` filled, or KILN_ERR_INVALID_ARGUMENT.
inline KilnResult read_surface(const KilnRenderSurface* in, Desc* out) {
    if (!in || in->size < sizeof(KilnRenderSurface)) return KILN_ERR_INVALID_ARGUMENT;
    if (in->flags & ~kKnownFlags) return KILN_ERR_INVALID_ARGUMENT;
    if (in->depth_mode > KILN_RENDER_DEPTH_PLAIN) return KILN_ERR_INVALID_ARGUMENT;
    for (double c : in->center)
        if (!std::isfinite(c) || std::fabs(c) > kMaxCenter) return KILN_ERR_INVALID_ARGUMENT;
    if (!finite3(in->right) || !finite3(in->up)) return KILN_ERR_INVALID_ARGUMENT;
    const float rl = length3(in->right), ul = length3(in->up);
    if (!(rl > 1e-6f) || !(ul > 1e-6f)) return KILN_ERR_INVALID_ARGUMENT;
    Desc d;
    if (in->flags & KILN_RENDER_SURFACE_LIGHT) {
        if (in->size < sizeof(KilnRenderLitSurface)) return KILN_ERR_INVALID_ARGUMENT;
        KilnRenderLitSurface lit{};
        std::memcpy(&lit, in, sizeof lit);
        d.light = lit.light;
        if (!d.light) return KILN_ERR_INVALID_ARGUMENT;
    }
    for (int k = 0; k < 3; ++k) d.right[k] = in->right[k] / rl, d.up[k] = in->up[k] / ul;
    const float cx = d.right[1] * d.up[2] - d.right[2] * d.up[1], cy = d.right[2] * d.up[0] - d.right[0] * d.up[2],
                cz = d.right[0] * d.up[1] - d.right[1] * d.up[0];
    if (std::sqrt(cx * cx + cy * cy + cz * cz) < 1e-3f) return KILN_ERR_INVALID_ARGUMENT;  // parallel: no surface
    if (!kfaces::in_range(in->width, 0, kMaxSize) || !kfaces::in_range(in->height, 0, kMaxSize) || !(in->width > 0) || !(in->height > 0))
        return KILN_ERR_INVALID_ARGUMENT;
    if (!in->texture) return KILN_ERR_INVALID_ARGUMENT;
    // with LIGHT a colour may be above 1 (KilnRenderLitSurface): what the picture gets back where the estimate dims it
    for (int k = 0; k < 4; ++k)
        if (!kfaces::in_range(in->tint[k], 0, d.light && k < 3 ? kMaxLitTint : 1)) return KILN_ERR_INVALID_ARGUMENT;
    for (float u : in->uv)
        if (!std::isfinite(u) || std::fabs(u) > 1e6f) return KILN_ERR_INVALID_ARGUMENT;
    if (!kfaces::in_range(in->depth_bias, 0, 1000) || !kfaces::in_range(in->depth_bias_rel, 0, 1)) return KILN_ERR_INVALID_ARGUMENT;
    d.flags = in->flags;
    std::memcpy(d.center, in->center, sizeof d.center);
    d.width = in->width, d.height = in->height;
    d.texture = in->texture;
    std::memcpy(d.tint, in->tint, sizeof d.tint);
    std::memcpy(d.uv, in->uv, sizeof d.uv);
    d.depth_mode = in->depth_mode;
    d.bias = in->depth_bias, d.bias_rel = in->depth_bias_rel;
    d.priority = in->priority;
    *out = d;
    return KILN_OK;
}

// Corner offsets from the center, metres, in the shader's order: top left, top right, bottom left, bottom right.
inline void corners(const Desc& d, float out[4][3]) {
    for (int k = 0; k < 3; ++k) {
        const float r = d.right[k] * d.width * 0.5f, u = d.up[k] * d.height * 0.5f;
        out[0][k] = -r + u;
        out[1][k] = r + u;
        out[2][k] = -r - u;
        out[3][k] = r - u;
    }
}

struct Surface {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    uint32_t session = 0;
    uint64_t seq = 0;
    uint32_t state = KILN_RENDER_SURFACE_LIVE, reason = KILN_RENDER_SURFACE_OK;
    Desc d;
    kui::rtex::SurfaceMeter meter;
    uint32_t why_not = KILN_RENDER_SURFACE_SHOWN_WAITING, tested = 0;
    uint64_t frame = 0;
    uint64_t ended = 0;
    char detail[128] = "";
    bool live() const { return state == KILN_RENDER_SURFACE_LIVE; }
};

struct FrameIn {
    bool camera = false;
    krender::Camera cam{};
    float width = 0, height = 0;
    bool depth = false;  // this frame's scene depth is there
};

// Sample the projected rectangle, not its bounding box. At an angle those include very different parts
// of the scene. Each ray goes through the actual texel centre, even with a reduced render resolution.
constexpr uint32_t kGrid = 17, kSamples = kGrid * kGrid;
struct Patch {
    struct Point {
        int32_t u, v;
        double x, y, z;  // camera ray (x,y,1), requested surface depth
    } points[kSamples];
    krender::Camera cam;
    double center[3];
};
inline bool project_patch(const Desc& d, const FrameIn& in, uint32_t w, uint32_t h, double jx, double jy, Patch* patch) {
    if (!in.camera || !w || !h || !(in.width > 0 && in.height > 0)) return false;
    patch->cam = in.cam;
    krender::to_camera(in.cam, d.center, patch->center);
    const double t = std::tan(in.cam.fov_y * 0.5);
    for (uint32_t i = 0; i < kSamples; ++i) {
        const double r = d.width * (double(i % kGrid) / (kGrid - 1) - 0.5);
        const double u = d.height * (double(i / kGrid) / (kGrid - 1) - 0.5);
        double world[3], view[3];
        for (int j = 0; j < 3; ++j) world[j] = d.center[j] + r * d.right[j] + u * d.up[j];
        krender::to_camera(in.cam, world, view);
        float px[3];
        if (!krender::project_camera(in.cam, view, in.width, in.height, px) ||
            !(px[0] >= 0 && px[0] < in.width && px[1] >= 0 && px[1] < in.height)) return false;
        auto& p = patch->points[i];
        // Like the drawing shaders, add this copy's jitter in render pixels. Undo it at the sampled texel centre
        // so the plane fit uses the ray that produced the depth, even at a clamped screen edge.
        p.u = static_cast<int32_t>(std::clamp(double(px[0]) * w / in.width + jx, 0.0, double(w - 1)));
        p.v = static_cast<int32_t>(std::clamp(double(px[1]) * h / in.height + jy, 0.0, double(h - 1)));
        p.x = (2 * (p.u + 0.5 - jx) / w - 1) * t * in.width / in.height;
        p.y = (1 - 2 * (p.v + 0.5 - jy) / h) * t;
        p.z = view[2];
    }
    return true;
}
inline KilnRenderProbe unknown(const char* why) {
    KilnRenderProbe out{};
    out.size = sizeof out;
    out.state = KILN_RENDER_PROBE_UNKNOWN;
    copy_text(out.detail, sizeof out.detail, why);
    return out;
}

// In perspective, reciprocal camera depth on a plane is linear in ray x,y. Solve the centred least
// squares problem, then turn ax + by + c = 1/z into a world normal and intersect the centre ray.
inline KilnRenderProbe fit_patch(const Patch& patch, double near_z, double far_z, const float* samples) {
    KilnRenderProbe out{};
    out.size = sizeof out;
    const double n = std::min(near_z, far_z), f = std::max(near_z, far_z);
    if (!(n > 0 && f > n && std::isfinite(f))) return unknown("the camera planes are unavailable");
    double mx = 0, my = 0, mz = 0, inv[kSamples]{};
    uint32_t count = 0;
    for (uint32_t i = 0; i < kSamples; ++i) {
        if (!(samples[i] >= 0 && samples[i] <= 1)) return unknown("the depth copy has an invalid value");
        if (!samples[i]) continue;
        const auto& p = patch.points[i];
        inv[i] = (n + samples[i] * (f - n)) / (n * f);
        mx += p.x, my += p.y, mz += inv[i];
        ++count;
        out.bias = std::max(out.bias, static_cast<float>(p.z - 1 / inv[i]));
    }
    if (!count) {
        out.state = KILN_RENDER_PROBE_MISS;
        return out;
    }
    if (!inv[kSamples / 2]) return unknown("the centre of the picture is over empty space");
    mx /= count, my /= count, mz /= count;
    double xx = 0, xy = 0, yy = 0, xz = 0, yz = 0;
    for (uint32_t i = 0; i < kSamples; ++i) {
        if (!inv[i]) continue;
        const double x = patch.points[i].x - mx, y = patch.points[i].y - my, z = inv[i] - mz;
        xx += x*x, xy += x*y, yy += y*y, xz += x*z, yz += y*z;
    }
    const double det = xx*yy - xy*xy;
    if (!(det > 1e-12 * xx*yy && xx > 1e-20 && yy > 1e-20)) return unknown("too few distinct depth samples to fit a plane");
    const double a = (xz*yy - yz*xy) / det, b = (yz*xx - xz*xy) / det, c = mz - a*mx - b*my;
    const double len = std::sqrt(a*a + b*b + c*c);
    const auto& v = patch.center;
    const double k = a*v[0] + b*v[1] + c*v[2];
    if (!(k > 0 && v[2] / k >= n && v[2] / k <= f && len > 0)) return unknown("the fitted surface is outside the view");
    const double ray[] = {v[0]/k, v[1]/k, v[2]/k}, normal[] = {-a/len, -b/len, -c/len};
    double direction[3];
    krender::quat_rotate(patch.cam.rot, normal, direction);
    krender::quat_rotate(patch.cam.rot, ray, out.position);
    for (int j = 0; j < 3; ++j) {
        out.position[j] += patch.cam.pos[j];
        out.normal[j] = static_cast<float>(direction[j]);
    }
    out.distance = static_cast<float>(std::hypot(ray[0], ray[1], ray[2]));
    for (uint32_t i = 0; i < kSamples; ++i) {
        if (!inv[i]) continue;
        const auto& p = patch.points[i];
        out.protrusion = std::max(out.protrusion, static_cast<float>((1 - (a*p.x + b*p.y + c) / inv[i]) / len));
    }
    out.state = KILN_RENDER_PROBE_HIT;
    return out;
}
struct Draw {
    KilnHandle handle = 0, texture = 0, light = 0;
    kui::rtex::SurfaceMeter meter;
    float clip[4][4] = {};  // clip-space corners (scene_surface.vert's order)
    float uv[4] = {}, tint[4] = {};
    float bias = 0, bias_rel = 0;
    bool test = false;
    void dim() {
        for (int i = 0; i < 3; ++i) {
            if (meter.brightness >= 0) tint[i] *= meter.brightness / 255.f;
            tint[i] = std::min(tint[i], 1.f);  // never brighter than the picture itself
        }
    }
};
struct Plan {
    std::vector<Draw> draws;                                // in drawing order
    std::vector<std::pair<KilnHandle, uint32_t>> skipped;  // live surfaces not drawn, and why (KILN_RENDER_SURFACE_SHOWN_*)
    bool depth_wanted = false;                              // a drawable surface may test against the depth
};

// The clip-space corners of `d` in this frame's view; false: nothing of it can be on screen (behind the near plane, all
// outside one side of the view, or a value that is not finite).
inline bool project(const Desc& d, const FrameIn& in, float clip[4][4]) {
    const kfaces::View v = kfaces::view_of(in.cam, in.width, in.height, d.center);
    float off[4][3];
    corners(d, off);
    int behind = 0, left = 0, right = 0, top = 0, bottom = 0;
    for (int i = 0; i < 4; ++i) {
        kfaces::to_clip(v, off[i], clip[i]);
        for (int k = 0; k < 4; ++k)
            if (!std::isfinite(clip[i][k])) return false;
        const float w = clip[i][3];
        if (clip[i][2] < 0) ++behind;  // z = distance - near
        if (clip[i][0] < -w) ++left;
        if (clip[i][0] > w) ++right;
        if (clip[i][1] < -w) ++top;
        if (clip[i][1] > w) ++bottom;
    }
    return behind < 4 && left < 4 && right < 4 && top < 4 && bottom < 4;
}

class Core {
public:
    // A new surface. KILN_OK with *out (also an UNAVAILABLE record, `refusal` set, when surfaces do not work here).
    // KILN_ERR_NOT_FOUND: `replaces` is no live surface of the owner (nothing changes).
    KilnResult create(KilnHandle handle, KilnOwner owner, const KilnRenderSurface* in, uint32_t session, uint32_t refusal,
                      const char* why) {
        Desc d;
        if (const KilnResult rc = read_surface(in, &d); rc != KILN_OK) return rc;
        Surface* old = nullptr;
        if (in->replaces) {
            auto it = s_.find(in->replaces);
            if (it == s_.end() || !it->second.live() || it->second.owner != owner) return KILN_ERR_NOT_FOUND;
            old = &it->second;
        }
        // the estimate so far goes on: without it each update would show the surface at its full tint until the next capture
        const int brightness = old && d.light && old->d.light == d.light ? old->meter.brightness : -1;
        if (old) end(*old, KILN_RENDER_SURFACE_REPLACED, "replaced by a newer surface of its mod");
        Surface& s = s_[handle];
        s = Surface{};
        s.handle = handle;
        s.owner = owner;
        s.session = session;
        s.seq = ++seq_;
        s.d = d;
        s.meter.brightness = brightness;
        if (refusal) finish(s, KILN_RENDER_SURFACE_UNAVAILABLE, refusal, why);
        return KILN_OK;
    }
    KilnResult info(KilnHandle handle, KilnRenderSurfaceInfo* out) const {
        if (!out || out->size < sizeof(KilnRenderSurfaceInfo)) return KILN_ERR_INVALID_ARGUMENT;
        auto it = s_.find(handle);
        if (it == s_.end()) return KILN_ERR_NOT_FOUND;
        const Surface& s = it->second;
        KilnRenderSurfaceInfo i{};
        i.size = sizeof i;
        i.state = s.state;
        i.reason = s.reason;
        i.why_not = s.live() ? s.why_not : static_cast<uint32_t>(KILN_RENDER_SURFACE_SHOWN_ENDED);
        i.tested = s.tested;
        i.reserved = static_cast<uint32_t>(s.meter.brightness + 1);
        i.frame = s.frame;
        copy_text(i.detail, sizeof i.detail, s.detail);
        *out = i;
        return KILN_OK;
    }
    KilnResult release(KilnHandle handle) {
        auto it = s_.find(handle);
        if (it == s_.end()) return KILN_ERR_NOT_FOUND;
        if (it->second.live()) end(it->second, KILN_RENDER_SURFACE_RELEASED, "released");
        return KILN_OK;
    }
    // surface_clear: ends the owner's live surfaces and forgets every record of it.
    void clear(KilnOwner owner) {
        std::erase_if(s_, [&](const auto& kv) { return kv.second.owner == owner; });
    }
    void owner_retired(KilnOwner owner) {
        for (auto& [h, s] : s_)
            if (s.owner == owner && s.live()) end(s, KILN_RENDER_SURFACE_OWNER, "its owner retired (the mod unloaded)");
    }
    // The client world `session` started (or stopped), as world faces: a surface made with no world takes a starting
    // one; one of another world ends when one starts, one of a stopping world ends.
    void world(uint32_t session, bool started) {
        for (auto& [h, s] : s_) {
            if (!s.live()) continue;
            if (started && !s.session) s.session = session;
            else if (started ? s.session != session : s.session == session)
                end(s, KILN_RENDER_SURFACE_WORLD, "the client world it was made in ended (left the game, joined another)");
        }
    }
    // This frame's draws in order (priority, then creation), and why the others are not drawn.
    Plan plan(const FrameIn& in) const {
        Plan p;
        std::vector<const Surface*> live;
        for (const auto& [h, s] : s_)
            if (s.live()) live.push_back(&s);
        std::sort(live.begin(), live.end(), [](const Surface* a, const Surface* b) {
            return a->d.priority != b->d.priority ? a->d.priority < b->d.priority : a->seq < b->seq;
        });
        for (const Surface* s : live) {
            const Desc& d = s->d;
            if (d.flags & KILN_RENDER_SURFACE_HIDDEN) {
                p.skipped.push_back({s->handle, KILN_RENDER_SURFACE_SHOWN_HIDDEN});
                continue;
            }
            if (d.depth_mode != KILN_RENDER_DEPTH_PLAIN) p.depth_wanted = true;
            if (!in.camera) {
                p.skipped.push_back({s->handle, KILN_RENDER_SURFACE_SHOWN_NO_CAMERA});
                continue;
            }
            if (d.depth_mode == KILN_RENDER_DEPTH_TESTED && !in.depth) {
                p.skipped.push_back({s->handle, KILN_RENDER_SURFACE_SHOWN_NO_DEPTH});
                continue;
            }
            Draw dr;
            if (!project(d, in, dr.clip)) {
                p.skipped.push_back({s->handle, KILN_RENDER_SURFACE_SHOWN_OUT_OF_VIEW});
                continue;
            }
            dr.handle = s->handle;
            dr.texture = d.texture;
            dr.light = d.light;
            if (dr.light) dr.meter = s->meter;
            std::memcpy(dr.uv, d.uv, sizeof dr.uv);
            std::memcpy(dr.tint, d.tint, sizeof dr.tint);
            dr.bias = d.bias, dr.bias_rel = d.bias_rel;
            dr.test = d.depth_mode == KILN_RENDER_DEPTH_TESTED || (d.depth_mode == KILN_RENDER_DEPTH_TESTED_OR_PLAIN && in.depth);
            p.draws.push_back(dr);
        }
        return p;
    }
    // What the frame (present count `presents`) did: the plan's draws were drawn, except `failed` (and why).
    void drawn(const Plan& p, uint64_t presents, const std::vector<std::pair<KilnHandle, uint32_t>>& failed) {
        for (const auto& [h, why] : p.skipped) mark(h, why, false, 0);
        for (const Draw& d : p.draws) {
            const auto f = std::find_if(failed.begin(), failed.end(), [&](const auto& x) { return x.first == d.handle; });
            if (f != failed.end()) mark(d.handle, f->second, false, 0);
            else mark(d.handle, KILN_RENDER_SURFACE_SHOWN, d.test, presents, d.light ? &d.meter : nullptr);
        }
    }
    // Live surfaces without HIDDEN: the overlay draws frames for them.
    uint32_t shown_count() const {
        uint32_t n = 0;
        for (const auto& [h, s] : s_) n += s.live() && !(s.d.flags & KILN_RENDER_SURFACE_HIDDEN);
        return n;
    }
    uint32_t live_count() const {
        uint32_t n = 0;
        for (const auto& [h, s] : s_) n += s.live();
        return n;
    }
    // Whether a live surface would test against the depth (the tap runs for it).
    bool depth_wanted() const {
        for (const auto& [h, s] : s_)
            if (s.live() && !(s.d.flags & KILN_RENDER_SURFACE_HIDDEN) && s.d.depth_mode != KILN_RENDER_DEPTH_PLAIN) return true;
        return false;
    }
    const Surface* find(KilnHandle h) const {
        auto it = s_.find(h);
        return it == s_.end() ? nullptr : &it->second;
    }
    size_t size() const { return s_.size(); }

private:
    // A record that never went live (refused) ends at once and is kept like an ended one.
    void finish(Surface& s, uint32_t state, uint32_t reason, const char* why) {
        s.state = state;
        s.reason = reason;
        s.why_not = KILN_RENDER_SURFACE_SHOWN_ENDED;
        s.ended = ++ended_seq_;
        copy_text(s.detail, sizeof s.detail, why);
        trim_ended(s.owner);
    }
    void end(Surface& s, uint32_t reason, const char* why) { finish(s, KILN_RENDER_SURFACE_ENDED, reason, why); }
    // The owner's oldest ended record goes past kEndedKept (surface_info answers NOT_FOUND for it then).
    void trim_ended(KilnOwner owner) {
        size_t n = 0;
        KilnHandle drop = 0;
        uint64_t oldest = UINT64_MAX;
        for (const auto& [h, s] : s_) {
            if (s.owner == owner && s.ended) {
                ++n;
                if (s.ended < oldest) oldest = s.ended, drop = h;
            }
        }
        if (n > kEndedKept && drop) s_.erase(drop);
    }
    void mark(KilnHandle h, uint32_t why, bool tested, uint64_t presents, const kui::rtex::SurfaceMeter* meter = nullptr) {
        auto it = s_.find(h);
        if (it == s_.end() || !it->second.live()) return;
        Surface& s = it->second;
        s.why_not = why;
        if (meter) s.meter = *meter;
        s.tested = tested ? 1 : 0;
        if (why == KILN_RENDER_SURFACE_SHOWN) s.frame = presents;
        s.detail[0] = 0;
        switch (why) {
            case KILN_RENDER_SURFACE_SHOWN_NO_TEXTURE: copy_text(s.detail, sizeof s.detail, "its render texture has no picture (not ready, or ended)"); break;
            case KILN_RENDER_SURFACE_SHOWN_NO_DEPTH: copy_text(s.detail, sizeof s.detail, "tested, and this frame had no scene depth: not drawn"); break;
            case KILN_RENDER_SURFACE_SHOWN_NO_CAMERA: copy_text(s.detail, sizeof s.detail, "no camera this frame (render.camera, a menu)"); break;
            case KILN_RENDER_SURFACE_SHOWN_GPU: copy_text(s.detail, sizeof s.detail, "the surfaces' pipeline could not be made on this GPU"); break;
            default: break;
        }
    }
    std::map<KilnHandle, Surface> s_;
    uint64_t seq_ = 0, ended_seq_ = 0;
};

// Why a surface made now cannot draw here (KILN_RENDER_SURFACE_OK: it can).
inline uint32_t refusal(const kfaces::Backend& b, char (&why)[128]) {
    why[0] = 0;
    if (!b.client) {
        copy_text(why, sizeof why, "scene surfaces exist only in a game client");
        return KILN_RENDER_SURFACE_NO_BACKEND;
    }
    if (b.overlay == 2) {
        std::snprintf(why, sizeof why, "Kiln's overlay does not draw in this session: %.78s", *b.overlay_why ? b.overlay_why : "its drawing is off");
        return KILN_RENDER_SURFACE_OVERLAY_OFF;
    }
    return KILN_RENDER_SURFACE_OK;
}

// The capability rows' text and state (scene_surface.cpp reports them). render.surface_pass: side, then the overlay.
inline kfaces::CapRow pass_row(const kfaces::Backend& b) {
    kfaces::CapRow r;
    if (!b.client) {
        r.reason = KILN_CAP_REASON_WRONG_SIDE;
        copy_text(r.text, sizeof r.text, "scene surfaces draw only in a game client");
    } else if (b.overlay == 2) {
        r.reason = KILN_CAP_REASON_FAULTED;
        std::snprintf(r.text, sizeof r.text, "Kiln's overlay does not draw in this session: %.140s", *b.overlay_why ? b.overlay_why : "its drawing is off");
    } else if (b.overlay == 0) {
        r.state = KILN_CAP_PENDING;
        r.reason = KILN_CAP_REASON_SESSION;
        copy_text(r.text, sizeof r.text, "waiting for Kiln's overlay to draw with Vulkan on the game's device");
    } else {
        r.state = KILN_CAP_AVAILABLE;
        r.reason = KILN_CAP_REASON_NONE;
    }
    return r;
}
// render.surface_depth: the pass, then the scene depth world faces read (ui.world_faces.depth).
inline kfaces::CapRow depth_row(const kfaces::Backend& b, const kfaces::DepthState& s) {
    kfaces::CapRow r = pass_row(b);
    if (r.state != KILN_CAP_AVAILABLE) return r;
    r = kfaces::depth_row(b, s);
    if (r.state == KILN_CAP_AVAILABLE) return r;
    if (!s.feature)
        copy_text(r.text, sizeof r.text,
                  "sigdb feature ui.world_faces.depth is off on this game build: TESTED surfaces are not drawn, TESTED_OR_PLAIN ones draw untested");
    return r;
}

}  // namespace ksurf
