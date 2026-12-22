// SPDX-License-Identifier: MIT
// prop_bounds_core.h: the reference transform against an independent oracle (a rotation matrix built from the
// quaternion, every corner moved separately), the union of parts, closed-box overlap, unknown-versus-empty, visibility,
// the overlap decision for each extent, dedup by incarnation, and the giant prop whose origin is outside the box.
#include "../prop_bounds_core.h"

#include <cstdio>
#include <limits>
#include <random>

static int g_checks = 0, g_failed = 0;
#define CHECK(c)                                                              \
    do {                                                                      \
        ++g_checks;                                                           \
        if (!(c)) {                                                           \
            ++g_failed;                                                       \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c);          \
        }                                                                     \
    } while (0)

using namespace kpb;

static bool near(double a, double b, double eps = 1e-6) { return std::fabs(a - b) <= eps * (1 + std::fabs(a) + std::fabs(b)); }

// Oracle: R from the unit quaternion as a 3x3 matrix (row-major), world = pos + R * (s ∘ p), every corner.
static Box oracle(const float lmin[3], const float lmax[3], const double pos[3], const double q_in[4], const double s[3]) {
    const double l = std::sqrt(q_in[0] * q_in[0] + q_in[1] * q_in[1] + q_in[2] * q_in[2] + q_in[3] * q_in[3]);
    const double x = q_in[0] / l, y = q_in[1] / l, z = q_in[2] / l, w = q_in[3] / l;
    const double R[3][3] = {{1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)},
                            {2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)},
                            {2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)}};
    Box b{{1e300, 1e300, 1e300}, {-1e300, -1e300, -1e300}};
    for (int c = 0; c < 8; ++c) {
        const double p[3] = {((c & 1) ? lmax[0] : lmin[0]) * s[0], ((c & 2) ? lmax[1] : lmin[1]) * s[1],
                             ((c & 4) ? lmax[2] : lmin[2]) * s[2]};
        for (int r = 0; r < 3; ++r) {
            const double v = pos[r] + R[r][0] * p[0] + R[r][1] * p[1] + R[r][2] * p[2];
            b.min[r] = std::min(b.min[r], v);
            b.max[r] = std::max(b.max[r], v);
        }
    }
    return b;
}

static Pose pose(double x, double y, double z, double qx = 0, double qy = 0, double qz = 0, double qw = 1, float sx = 1,
                 float sy = 1, float sz = 1) {
    Pose p{};
    p.pos[0] = x, p.pos[1] = y, p.pos[2] = z;
    p.rot[0] = static_cast<float>(qx), p.rot[1] = static_cast<float>(qy), p.rot[2] = static_cast<float>(qz),
    p.rot[3] = static_cast<float>(qw);
    p.scale[0] = sx, p.scale[1] = sy, p.scale[2] = sz;
    return p;
}

static Part part_box(const Pose& at, float x0, float y0, float z0, float x1, float y1, float z1, bool geometry = true,
                     Hidden hidden = Hidden::No) {
    Part p{};
    p.placed = true;
    p.pose = at;
    p.model = PartModel::Bounds;
    p.lmin[0] = x0, p.lmin[1] = y0, p.lmin[2] = z0;
    p.lmax[0] = x1, p.lmax[1] = y1, p.lmax[2] = z1;
    p.geometry_known = true;
    p.geometry = geometry;
    p.hidden = hidden;
    return p;
}

static void test_identity_and_negative() {
    const float lo[3] = {-1, 0, -2}, hi[3] = {1, 3, 2};
    Pose p = pose(-100.25, -5, -200.5);
    CHECK(valid_pose(p));
    Box b{};
    CHECK(world_box(lo, hi, p, &b));
    CHECK(near(b.min[0], -101.25) && near(b.max[0], -99.25));
    CHECK(near(b.min[1], -5) && near(b.max[1], -2));
    CHECK(near(b.min[2], -202.5) && near(b.max[2], -198.5));
}

static void test_rotation_90_y() {
    // 90° about +Y: (x, y, z) -> (z, y, -x)
    const double h = std::sqrt(0.5);
    const float lo[3] = {0, 0, 0}, hi[3] = {2, 1, 1};
    Pose p = pose(10, 0, 10, 0, h, 0, h);
    CHECK(valid_pose(p));
    Box b{};
    CHECK(world_box(lo, hi, p, &b));
    CHECK(near(b.min[0], 10, 1e-5) && near(b.max[0], 11, 1e-5));
    CHECK(near(b.min[2], 8, 1e-5) && near(b.max[2], 10, 1e-5));
    CHECK(near(b.min[1], 0, 1e-5) && near(b.max[1], 1, 1e-5));
}

static void test_oracle_random() {
    std::mt19937 rng(1234);
    std::uniform_real_distribution<double> u(-1, 1), big(-5000, 5000), sc(0.1, 4);
    int agree = 0;
    for (int i = 0; i < 2000; ++i) {
        float lo[3], hi[3];
        for (int a = 0; a < 3; ++a) {
            const double c = u(rng) * 5, e = std::fabs(u(rng)) * 6;
            lo[a] = static_cast<float>(c - e), hi[a] = static_cast<float>(c + e);
        }
        const double pos[3] = {big(rng), big(rng) * 0.2, big(rng)};
        double q[4] = {u(rng), u(rng), u(rng), u(rng)};
        double s[3] = {sc(rng), sc(rng), sc(rng)};
        if (i % 7 == 0) s[1] = -s[1];  // a mirrored part
        Pose p = pose(pos[0], pos[1], pos[2], q[0], q[1], q[2], q[3], static_cast<float>(s[0]), static_cast<float>(s[1]),
                      static_cast<float>(s[2]));
        if (!valid_pose(p)) continue;
        // the oracle sees the same float quaternion and scale the core sees
        const double qf[4] = {p.rot[0], p.rot[1], p.rot[2], p.rot[3]};
        const double sf[3] = {p.scale[0], p.scale[1], p.scale[2]};
        Box b{};
        if (!world_box(lo, hi, p, &b)) continue;
        const Box o = oracle(lo, hi, pos, qf, sf);
        bool same = true;
        for (int a = 0; a < 3; ++a) same = same && near(b.min[a], o.min[a], 1e-12) && near(b.max[a], o.max[a], 1e-12);
        agree += same;
    }
    CHECK(agree == 2000);
}

static void test_nonuniform_scale_rotated() {
    // 45° about +Y with scale (4, 1, 0.5): the enclosing box of the rotated, scaled box, not a moved local box
    const double a = M_PI / 4, h = std::sin(a / 2), c = std::cos(a / 2);
    const float lo[3] = {-1, -1, -1}, hi[3] = {1, 1, 1};
    Pose p = pose(0, 0, 0, 0, h, 0, c, 4, 1, 0.5f);
    CHECK(valid_pose(p));
    Box b{};
    CHECK(world_box(lo, hi, p, &b));
    const double ex = (4 + 0.5) * std::sqrt(0.5);  // |4 cos45| + |0.5 sin45|
    CHECK(near(b.max[0], ex, 1e-5) && near(b.min[0], -ex, 1e-5));
    CHECK(near(b.max[2], ex, 1e-5) && near(b.max[1], 1, 1e-6));
}

static void test_bad_inputs() {
    const float lo[3] = {0, 0, 0}, hi[3] = {1, 1, 1}, inv[3] = {2, 0, 0};
    Pose p = pose(0, 0, 0);
    CHECK(valid_pose(p));
    Box b{};
    CHECK(!world_box(inv, hi, p, &b));  // inverted local box
    const float nan_lo[3] = {NAN, 0, 0};
    CHECK(!world_box(nan_lo, hi, p, &b));
    Pose z = pose(0, 0, 0, 0, 0, 0, 0);
    CHECK(!valid_pose(z));  // zero quaternion
    Pose n = pose(NAN, 0, 0);
    CHECK(!valid_pose(n));
    Pose s = pose(0, 0, 0, 0, 0, 0, 1, INFINITY);
    CHECK(!valid_pose(s));
    Pose u = pose(0, 0, 0, 0, 0, 0, 2);  // a non-unit rotation is allowed
    CHECK(valid_pose(u) && world_box(lo, hi, u, &b) && b.max[0] == 1);
}

static void test_boundary_touch() {
    Box b{{0, 0, 0}, {1, 1, 1}};
    const double q0[3] = {1, 0, 0}, q1[3] = {2, 1, 1};  // shares the face x = 1
    CHECK(overlaps(b, q0, q1));
    const double e0[3] = {1, 1, 1}, e1[3] = {1, 1, 1};  // a point on the corner
    CHECK(overlaps(b, e0, e1));
    const double m0[3] = {1.000001, 0, 0}, m1[3] = {2, 1, 1};
    CHECK(!overlaps(b, m0, m1));
    const double v0[3] = {0, 0, 0}, v1[3] = {-1, 1, 1};
    CHECK(!valid_query(v0, v1) && valid_query(e0, e1));
}

static void test_offset_children_union() {
    // a root without a model (helper), two offset children with boxes: the union of the children only
    Part parts[3];
    parts[0] = Part{};
    parts[0].placed = true;
    parts[0].pose = pose(0, 0, 0);
    parts[0].model = PartModel::None;
    parts[1] = part_box(pose(10, 0, 0), -1, 0, -1, 1, 2, 1);
    parts[2] = part_box(pose(-4, 5, 3), -0.5f, -0.5f, -0.5f, 0.5f, 0.5f, 0.5f);
    const Geometry g = measure(parts, 3);
    CHECK(g.parts == 3 && g.model.known && g.model.any);
    CHECK(near(g.model.box.min[0], -4.5) && near(g.model.box.max[0], 11));
    CHECK(near(g.model.box.min[1], 0) && near(g.model.box.max[1], 5.5));
    CHECK(near(g.model.box.min[2], -1) && near(g.model.box.max[2], 3.5));
    CHECK(g.visible.known && g.visible.visible);
}

static void test_absent_unknown_hidden() {
    // absent: every part known to have no model -> known, no box, known invisible (false)
    Part none{};
    none.model = PartModel::None;
    Geometry g = measure(&none, 1);
    CHECK(g.model.known && !g.model.any && g.visible.known && !g.visible.visible);
    // unknown: one part's model unknown -> the whole extent unknown (null), reason passed through
    Part two[2] = {part_box(pose(0, 0, 0), 0, 0, 0, 1, 1, 1), Part{}};
    two[1].model = PartModel::Unknown;
    two[1].model_reason = 42;
    g = measure(two, 2);
    CHECK(!g.model.known && !g.model.any && g.model.reason == 42);
    CHECK(g.visible.known && g.visible.visible);  // one known visible part is enough for "visible"
    // unknown and nothing proven visible: visibility unknown (null), never false
    two[0].hidden = Hidden::Yes;
    g = measure(two, 2);
    CHECK(!g.visible.known);
    // hidden: known geometry, every part hidden -> known invisible; the box still counts
    Part h = part_box(pose(0, 0, 0), 0, 0, 0, 1, 1, 1, true, Hidden::Yes);
    g = measure(&h, 1);
    CHECK(g.model.known && g.model.any && g.visible.known && !g.visible.visible);
    // hide flag unreadable -> visibility unknown
    h.hidden = Hidden::Unknown;
    g = measure(&h, 1);
    CHECK(!g.visible.known);
    // an empty LOD 0 (known no geometry) -> known invisible even if not hidden
    Part e = part_box(pose(0, 0, 0), 0, 0, 0, 1, 1, 1, false, Hidden::No);
    g = measure(&e, 1);
    CHECK(g.visible.known && !g.visible.visible && g.model.known && !g.model.any);
    // geometry unknown -> visibility unknown
    e.geometry_known = false;
    g = measure(&e, 1);
    CHECK(!g.visible.known);
    // unplaced part with a model -> extent unknown (kReasonUnplaced)
    Part u = part_box(pose(0, 0, 0), 0, 0, 0, 1, 1, 1);
    u.placed = false;
    g = measure(&u, 1);
    CHECK(!g.model.known && g.model.reason == kReasonUnplaced && !g.visible.known);
    // a bad pose -> extent unknown (kReasonBadBox)
    Part b = part_box(pose(0, 0, 0, 0, 0, 0, 0), 0, 0, 0, 1, 1, 1);
    g = measure(&b, 1);
    CHECK(!g.model.known && g.model.reason == kReasonBadBox && !g.visible.known);
}

static void test_decide() {
    const double q0[3] = {0, 0, 0}, q1[3] = {10, 10, 10};
    Extent hit{true, true, {{5, 5, 5}, {6, 6, 6}}, 0};
    Extent miss{true, true, {{20, 20, 20}, {21, 21, 21}}, 0};
    Extent none{true, false, {}, 0};
    Extent unknown{};
    CHECK(decide(hit, q0, q1).match_model);
    CHECK(!decide(miss, q0, q1).match_model && !decide(miss, q0, q1).undecided);
    CHECK(!decide(none, q0, q1).match_model && !decide(none, q0, q1).undecided);
    CHECK(decide(unknown, q0, q1).undecided && !decide(unknown, q0, q1).match_model);
    // A bounded unknown is undecided only where its box meets the query, and never a match.
    Extent far_bound{false, true, {{20, 20, 20}, {21, 21, 21}}, 4, true};
    Extent touching{false, true, {{10, 5, 5}, {21, 6, 6}}, 4, true};
    CHECK(!decide(far_bound, q0, q1).match_model && !decide(far_bound, q0, q1).undecided);
    CHECK(decide(touching, q0, q1).undecided && !decide(touching, q0, q1).match_model);
}

static void test_quarter_turn_contact() {
    Part wall = part_box(pose(0, 0, 0, 0, 1, 0, 1), 0, 0, 0, 0, 1, 1);
    const double low[3] = {1, 0, -1}, high[3] = {2, 1, 1};
    CHECK(decide(measure(&wall, 1).model, low, high).match_model);
}

static void test_rotated_closed_faces() {
    // Unit direction (0,3,0,4)/5 gives x'=7x/25+24z/25 and z'=-24x/25+7z/25.
    // Mirrored and nonuniform, with a contact point exactly on the transformed corner.
    Part wall = part_box(pose(100, 4, 100, 0, 3, 0, 4, -5, 2, 0.5f), 0, 0, 0, 5, 1, 0);
    auto g = measure(&wall, 1);
    const double touch[3] = {93, 6, 124};
    CHECK(g.model.known && g.model.box.min[0] == 93 && g.model.box.max[2] == 124);
    CHECK(decide(g.model, touch, touch).match_model);
    // Under an exact quarter turn, even an enormous X scale cannot affect world X.
    wall = part_box(pose(0, 0, 0, 0, 1, 0, 1, -1e20f, 3, 0.5f), 1, 0, 2, 2, 1, 4);
    g = measure(&wall, 1);
    CHECK(g.model.known && g.model.box.min[0] == 1 && g.model.box.max[0] == 2);
    const float huge = std::numeric_limits<float>::max();
    wall = part_box(pose(0, 0, 0, 0, huge, 0, huge, -huge, 2, huge), -huge, 0, -huge, huge, 1, huge);
    g = measure(&wall, 1);
    const double product = static_cast<double>(huge) * huge;
    CHECK(g.model.known && g.model.box.max[0] == product && g.model.box.min[2] == -product);
    for (float invalid : {NAN, INFINITY, -INFINITY}) {
        wall.pose.scale[1] = invalid;
        CHECK(!measure(&wall, 1).model.known);
        wall.pose.scale[1] = 2;
        wall.pose.rot[1] = invalid;
        CHECK(!measure(&wall, 1).model.known);
        wall.pose.rot[1] = huge;
    }
}

static void test_giant_anchor_outside() {
    // a prop whose origin is far outside the selection but whose model reaches into it: a match (never by origin)
    Part giant = part_box(pose(-300, 0, -300), -400, -10, -400, 400, 50, 400);
    const Geometry g = measure(&giant, 1);
    const double q0[3] = {50, 0, 50}, q1[3] = {60, 5, 60};
    CHECK(g.model.known && g.model.any);
    const Decision d = decide(g.model, q0, q1);
    CHECK(d.match_model);
    // Conversely an anchor inside the selection need not put an offset model inside it.
    Part small = part_box(pose(55, 2, 55), 6, 0, -1, 7, 1, 1);
    const Geometry s = measure(&small, 1);
    CHECK(!decide(s.model, q0, q1).match_model);
}

static void test_dedup() {
    Seen seen;
    CHECK(seen.insert(5000, 7));
    CHECK(!seen.insert(5000, 7));  // the same incarnation reached twice
    CHECK(seen.insert(5000, 8));   // a reused id: another prop
    CHECK(seen.insert(4999, 7));
    CHECK(!seen.insert(4999, 7));
}

int main() {
    test_identity_and_negative();
    test_rotation_90_y();
    test_oracle_random();
    test_nonuniform_scale_rotated();
    test_bad_inputs();
    test_boundary_touch();
    test_offset_children_union();
    test_absent_unknown_hidden();
    test_decide();
    test_quarter_turn_contact();
    test_rotated_closed_faces();
    test_giant_anchor_outside();
    test_dedup();
    std::printf("prop_bounds_test: %d checks, %d failures\n", g_checks, g_failed);
    return g_failed ? 1 : 0;
}
