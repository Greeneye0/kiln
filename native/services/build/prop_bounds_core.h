// SPDX-License-Identifier: MIT
// kiln.build prop extents (33.x, api-geometry): the pure part, host-tested (tests/prop_bounds_test.cpp). No game memory.
// A prop is its top-level entity plus every loaded entity whose parent chain reaches it (its parts). Each part with a
// model contributes the eight corners of its model's local box (keen::RenderModel.boundingBox, kiln.internal.model_ref)
// moved by that part's own CurrentTransform (world metres; the engine keeps a child's CurrentTransform in the world frame:
// docs/re/mounts.md, the Root fallback copies the parent's whole CurrentTransform). Point p of the local box goes to
// position + R(q) * (scale ∘ p): nonuniform scale in the model's frame, then the rotation, then the translation. All
// eight corners are moved and enclosed, so a rotated box gives its true enclosing world box, never a moved local one.
// Each source (model, collider) is united separately. Unknown is never empty: a part whose model or placement is not
// known makes the whole prop's model extent unknown (null), and an overlap query that met it is incomplete.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <vector>

namespace kpb {

struct Box {
    double min[3], max[3];
};

// A part's pose as kiln.world gives it (KilnTransform: metres, quaternion x y z w, per-axis scale).
struct Pose {
    double pos[3];
    float rot[4];
    float scale[3];
};

inline bool finite3(const double* v) { return std::isfinite(v[0]) && std::isfinite(v[1]) && std::isfinite(v[2]); }

// A usable pose: finite position and scale, a quaternion of nonzero finite length (normalised here). Nonuniform and
// negative scales are kept (a mirrored part still has eight corners).
inline bool normalise(Pose* p) {
    if (!finite3(p->pos)) return false;
    for (float s : p->scale)
        if (!std::isfinite(s)) return false;
    double q[4] = {p->rot[0], p->rot[1], p->rot[2], p->rot[3]};
    const double len = std::sqrt(q[0] * q[0] + q[1] * q[1] + q[2] * q[2] + q[3] * q[3]);
    if (!std::isfinite(len) || !(len > 1e-6)) return false;
    for (int i = 0; i < 4; ++i) p->rot[i] = static_cast<float>(q[i] / len);
    return true;
}

// v rotated by the unit quaternion q (x y z w).
inline void rotate(const float q[4], const double v[3], double out[3]) {
    const double x = q[0], y = q[1], z = q[2], w = q[3];
    // t = 2 * cross(q.xyz, v); v' = v + w * t + cross(q.xyz, t)
    const double tx = 2 * (y * v[2] - z * v[1]);
    const double ty = 2 * (z * v[0] - x * v[2]);
    const double tz = 2 * (x * v[1] - y * v[0]);
    out[0] = v[0] + w * tx + (y * tz - z * ty);
    out[1] = v[1] + w * ty + (z * tx - x * tz);
    out[2] = v[2] + w * tz + (x * ty - y * tx);
}

// The world box enclosing the local box [lmin, lmax] under `pose` (normalised). False for an inverted or non-finite box.
inline bool world_box(const float lmin[3], const float lmax[3], const Pose& pose, Box* out) {
    for (int a = 0; a < 3; ++a)
        if (!std::isfinite(lmin[a]) || !std::isfinite(lmax[a]) || lmin[a] > lmax[a]) return false;
    Box b{{INFINITY, INFINITY, INFINITY}, {-INFINITY, -INFINITY, -INFINITY}};
    for (int c = 0; c < 8; ++c) {
        const double local[3] = {static_cast<double>((c & 1) ? lmax[0] : lmin[0]) * pose.scale[0],
                                 static_cast<double>((c & 2) ? lmax[1] : lmin[1]) * pose.scale[1],
                                 static_cast<double>((c & 4) ? lmax[2] : lmin[2]) * pose.scale[2]};
        double w[3];
        rotate(pose.rot, local, w);
        for (int a = 0; a < 3; ++a) {
            const double v = pose.pos[a] + w[a];
            b.min[a] = std::min(b.min[a], v);
            b.max[a] = std::max(b.max[a], v);
        }
    }
    if (!finite3(b.min) || !finite3(b.max)) return false;
    *out = b;
    return true;
}

inline void unite(Box* into, bool* has, const Box& b) {
    if (!*has) {
        *into = b;
        *has = true;
        return;
    }
    for (int a = 0; a < 3; ++a) {
        into->min[a] = std::min(into->min[a], b.min[a]);
        into->max[a] = std::max(into->max[a], b.max[a]);
    }
}

// Closed boxes: touching faces, edges or corners overlap.
inline bool overlaps(const Box& b, const double qmin[3], const double qmax[3]) {
    for (int a = 0; a < 3; ++a)
        if (b.max[a] < qmin[a] || b.min[a] > qmax[a]) return false;
    return true;
}

// ---- one prop's parts -----------------------------------------------------------------------------------------------

// What the resolver said about one part's model (kiln.internal.model_ref, a TEMPLATE reference).
enum class PartModel : uint8_t {
    None,     // known: the part has no model (no template, no ModelResource, or an empty model reference)
    Bounds,   // the model's local box is known (lmin/lmax); geometry says whether LOD 0 draws anything
    Unknown,  // not known here (no model data in this process, layout, not ready, missing resource, no resolver)
};

enum class Hidden : uint8_t { No, Yes, Unknown };

struct Part {
    bool placed = false;  // the part's CurrentTransform was read (pose is valid after normalise)
    Pose pose{};
    PartModel model = PartModel::Unknown;
    uint32_t model_reason = 0;  // the caller's reason code when model == Unknown (first one wins)
    float lmin[3]{}, lmax[3]{};
    bool geometry = false;      // Bounds: LOD 0 has renderable geometry (KILN_MODEL_HAS_GEOMETRY)
    bool geometry_known = false;
    Hidden hidden = Hidden::No;  // the part's Hide.isHidden
};

// Reason codes this core sets (the caller maps them onto the ABI's KILN_BUILD_GEO_REASON_*); the caller's own model
// reasons pass through unchanged.
inline constexpr uint32_t kReasonUnplaced = 0x100;  // a part with a model has no readable CurrentTransform
inline constexpr uint32_t kReasonBadBox = 0x101;    // a part's box or pose did not give a finite world box

struct Extent {
    bool known = false;  // the union below is the complete extent of every part (or the prop is known to have none)
    bool any = false;    // known and at least one part has a box
    Box box{};
    uint32_t reason = 0;  // !known: why
};

struct Visibility {
    bool known = false;
    bool visible = false;
};

struct Geometry {
    Extent model;
    Visibility visible;
    uint32_t parts = 0;
};

// The model extent and visibility of a prop from its parts (parts[0] is the top-level entity). A prop is visible when
// some part draws known geometry and is known not hidden; known invisible when every part is known to draw nothing
// (no model, an empty LOD 0, or hidden); unknown otherwise. Hidden parts still count for the extent (the box is where
// the geometry is, whether drawn this moment or not).
inline Geometry measure(const Part* parts, size_t count) {
    Geometry g{};
    g.parts = static_cast<uint32_t>(count);
    bool model_known = true, any_box = false, visible = false, invisible_known = true;
    uint32_t reason = 0;
    Box u{};
    for (size_t i = 0; i < count; ++i) {
        const Part& p = parts[i];
        switch (p.model) {
        case PartModel::None:
            break;
        case PartModel::Unknown:
            model_known = false;
            invisible_known = false;
            if (!reason) reason = p.model_reason;
            break;
        case PartModel::Bounds: {
            Pose pose = p.pose;
            Box b{};
            if (!p.placed) {
                model_known = false;
                if (!reason) reason = kReasonUnplaced;
            } else if (!normalise(&pose) || !world_box(p.lmin, p.lmax, pose, &b)) {
                model_known = false;
                if (!reason) reason = kReasonBadBox;
            } else {
                unite(&u, &any_box, b);
            }
            if (!p.geometry_known) invisible_known = false;
            else if (p.geometry && p.hidden == Hidden::No) visible = true;
            else if (p.geometry && p.hidden == Hidden::Unknown) invisible_known = false;
            break;
        }
        }
    }
    g.model.known = model_known;
    g.model.any = model_known && any_box;
    if (g.model.any) g.model.box = u;
    g.model.reason = model_known ? 0 : reason;
    g.visible.known = visible || invisible_known;
    g.visible.visible = visible;
    return g;
}

// ---- overlap bookkeeping ----------------------------------------------------------------------------------------------

// Which extents decide a match.
enum Extents : uint32_t { kModel = 1, kCollider = 2, kEither = 3 };

struct Decision {
    bool match_model = false, match_collider = false;
    bool undecided = false;  // neither a match nor a proven miss for the requested extents
};

// A candidate's decision against the closed query box. Either: a known overlap of one extent is a match even when the
// other is unknown; a miss needs every requested extent known and missing.
inline Decision decide(uint32_t extents, const Extent& model, const Extent& collider, const double qmin[3],
                       const double qmax[3]) {
    Decision d{};
    bool unknown = false;
    if (extents & kModel) {
        if (!model.known) unknown = true;
        else if (model.any && overlaps(model.box, qmin, qmax)) d.match_model = true;
    }
    if (extents & kCollider) {
        if (!collider.known) unknown = true;
        else if (collider.any && overlaps(collider.box, qmin, qmax)) d.match_collider = true;
    }
    d.undecided = unknown && !d.match_model && !d.match_collider;
    return d;
}

// Distinct props by (entity, incarnation): an entity id the engine reused for a new incarnation is a different prop;
// the same incarnation reached twice (a child and its parent both in the scan) is one.
struct Seen {
    std::vector<uint64_t> keys;
    static uint64_t key(uint32_t entity, uint32_t incarnation) { return (uint64_t{incarnation} << 32) | entity; }
    bool insert(uint32_t entity, uint32_t incarnation) {
        const uint64_t k = key(entity, incarnation);
        auto it = std::lower_bound(keys.begin(), keys.end(), k);
        if (it != keys.end() && *it == k) return false;
        keys.insert(it, k);
        return true;
    }
};

// The query box: finite, not inverted (a point box is allowed). Coordinates in world metres.
inline bool valid_query(const double qmin[3], const double qmax[3]) {
    if (!finite3(qmin) || !finite3(qmax)) return false;
    for (int a = 0; a < 3; ++a)
        if (qmin[a] > qmax[a]) return false;
    return true;
}

}  // namespace kpb
