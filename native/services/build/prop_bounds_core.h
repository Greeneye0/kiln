// SPDX-License-Identifier: MIT
// kiln.build prop extents (33.x, api-geometry): the pure part, host-tested (tests/prop_bounds_test.cpp). No game memory.
// A prop is its top-level entity plus every loaded entity whose parent chain reaches it (its parts). Each part with a
// model contributes the eight corners of its model's local box (keen::RenderModel.boundingBox, kiln.internal.model_ref)
// moved by that part's own CurrentTransform (world metres; the engine keeps a child's CurrentTransform in the world frame:
// docs/re/mounts.md, the Root fallback copies the parent's whole CurrentTransform). Point p of the local box goes to
// position + R(q) * (scale ∘ p): nonuniform scale in the model's frame, then the rotation, then the translation. All
// eight corners are moved and enclosed, so a rotated box gives its true enclosing world box, never a moved local one.
// Unknown is never empty: a part whose model or placement is not
// known makes the whole prop's model extent unknown (null), and an overlap query that met it is incomplete. The one
// exception is a bounded extent (Extent::bounded, collider queries only): unknown, but it cannot reach outside its box.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <unordered_set>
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

// Validate the original pose. Rounding a normalised quaternion back to float can move a touching face.
inline bool valid_pose(const Pose& p) {
    if (!finite3(p.pos)) return false;
    for (float s : p.scale)
        if (!std::isfinite(s)) return false;
    double norm2 = 0;
    for (float q : p.rot) {
        if (!std::isfinite(q)) return false;
        norm2 += static_cast<double>(q) * q;
    }
    return norm2 > 1e-12;  // retain the minimum usable length of 1e-6
}

// Build the rotation in double from the original float lanes. Form each coefficient before applying scale:
// for a quarter turn the zero coefficient stays exactly zero even on very long, thin, mirrored models.
struct Rotation {
    double m[3][3], norm2;
    explicit Rotation(const float* q) {
        const double x = q[0], y = q[1], z = q[2], w = q[3];
        const double xx = x * x, yy = y * y, zz = z * z, ww = w * w;
        norm2 = xx + yy + zz + ww;
        m[0][0] = (ww + xx) - (yy + zz); m[0][1] = 2 * (x * y - w * z); m[0][2] = 2 * (x * z + w * y);
        m[1][0] = 2 * (x * y + w * z); m[1][1] = (ww + yy) - (xx + zz); m[1][2] = 2 * (y * z - w * x);
        m[2][0] = 2 * (x * z - w * y); m[2][1] = 2 * (y * z + w * x); m[2][2] = (ww + zz) - (xx + yy);
    }
    double apply(int axis, double x, double y, double z) const {
        const auto& r = m[axis];
        return (r[0] * x + r[1] * y + r[2] * z) / norm2;
    }
};

inline bool world_box(const float lmin[3], const float lmax[3], const Pose& pose, Box* out) {
    if (!valid_pose(pose)) return false;
    const Rotation rotation(pose.rot);
    for (int a = 0; a < 3; ++a)
        if (!std::isfinite(lmin[a]) || !std::isfinite(lmax[a]) || lmin[a] > lmax[a]) return false;
    Box b{{INFINITY, INFINITY, INFINITY}, {-INFINITY, -INFINITY, -INFINITY}};
    for (int c = 0; c < 8; ++c) {
        const double local[3] = {static_cast<double>((c & 1) ? lmax[0] : lmin[0]) * pose.scale[0],
                                 static_cast<double>((c & 2) ? lmax[1] : lmin[1]) * pose.scale[1],
                                 static_cast<double>((c & 4) ? lmax[2] : lmin[2]) * pose.scale[2]};
        for (int a = 0; a < 3; ++a) {
            const double v = pose.pos[a] + rotation.apply(a, local[0], local[1], local[2]);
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
    None,     // known: the part has no model (no ModelResource or an empty model reference)
    Bounds,   // the model's local box is known (lmin/lmax); geometry says whether LOD 0 draws anything
    Unknown,  // not known here (no model data in this process, layout, not ready, missing resource, no resolver)
};

enum class Hidden : uint8_t { No, Yes, Unknown };

struct Part {
    bool placed = false;  // the part's CurrentTransform was read (world_box validates the pose)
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
// kiln-game-value: not a game value: Kiln's own reason codes (above the caller's model reasons), mapped by the caller onto KILN_BUILD_GEO_REASON_*
inline constexpr uint32_t kReasonUnplaced = 0x100;  // a part with a model has no readable CurrentTransform
// kiln-game-value: not a game value: Kiln's own reason code (see above)
inline constexpr uint32_t kReasonBadBox = 0x101;    // a part's box or pose did not give a finite world box

struct Extent {
    bool known = false;  // the union below is the complete extent of every part (or the prop is known to have none)
    bool any = false;    // at least one box is in the union
    Box box{};
    uint32_t reason = 0;  // !known: why
    // !known, but nothing of the prop is outside `box`: it holds the known parts and all that each other part can reach.
    bool bounded = false;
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
            if (p.geometry_known && !p.geometry) break;
            Box b{};
            if (!p.placed) {
                model_known = false;
                invisible_known = false;
                if (!reason) reason = kReasonUnplaced;
                break;
            } else if (!world_box(p.lmin, p.lmax, p.pose, &b)) {
                model_known = false;
                invisible_known = false;
                if (!reason) reason = kReasonBadBox;
                break;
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

struct Decision {
    bool match_model = false;
    bool undecided = false;
};

// An unknown prop is undecided wherever it is, unless it is bounded and wholly outside the query: then it is decided, no
// match. It is never a match on the strength of its known parts.
inline Decision decide(const Extent& model, const double qmin[3], const double qmax[3]) {
    if (model.known) return {model.any && overlaps(model.box, qmin, qmax), false};
    return {false, !model.bounded || overlaps(model.box, qmin, qmax)};
}

// Distinct props by (entity, incarnation): an entity id the engine reused for a new incarnation is a different prop;
// the same incarnation reached twice (a child and its parent both in the scan) is one.
struct Seen {
    std::unordered_set<uint64_t> keys;
    static uint64_t key(uint32_t entity, uint32_t incarnation) { return (uint64_t{incarnation} << 32) | entity; }
    bool insert(uint32_t entity, uint32_t incarnation) {
        return keys.insert(key(entity, incarnation)).second;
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
