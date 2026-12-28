// SPDX-License-Identifier: MIT
// kiln.render's scene surfaces, the pure core (scene_surface_core.h, 0.2.0-dev.33.3): the request checks, the records
// (create, replace, release, clear, the owner's and the world's end, refusals), each frame's plan (order, hidden, no
// camera, no depth, out of view, the clip-space corners), what a frame did (why_not, tested, frame), the capability rows.
// Linux host only: no game, GPU or Wine.
#include <cmath>
#include <cstdio>
#include <cstring>
#include <limits>
#include <vector>
#include "../scene_surface_core.h"

static int checks = 0, failures = 0;
#define CHECK(x) do { ++checks; if (!(x)) { ++failures; std::printf("FAIL line %d: %s\n", __LINE__, #x); } } while (0)

namespace {

KilnHandle g_next = 9000;
constexpr float kNan = std::numeric_limits<float>::quiet_NaN();

KilnRenderSurface surface(double z = 10, KilnHandle texture = 77) {
    KilnRenderSurface s{};
    s.size = sizeof s;
    s.center[2] = z;
    s.right[0] = 1;
    s.up[1] = 1;
    s.width = 2;
    s.height = 2;
    s.texture = texture;
    for (float& t : s.tint) t = 1;
    s.uv[0] = s.uv[1] = 1;
    s.depth_mode = KILN_RENDER_DEPTH_TESTED;
    return s;
}
// A camera at the origin looking along +z (x right, y up), 90 degrees vertical field, near plane 0.1 m.
ksurf::FrameIn frame_in(bool depth = true) {
    ksurf::FrameIn in;
    in.camera = true;
    in.cam = krender::Camera{{0, 0, 0}, {0, 0, 0, 1}, 1.5707964f, 0.1f};
    in.width = 1920;
    in.height = 1080;
    in.depth = depth;
    return in;
}
KilnHandle make(ksurf::Core& c, KilnOwner owner, const KilnRenderSurface& s, KilnResult* rc = nullptr, uint32_t session = 1) {
    const KilnHandle h = ++g_next;
    const KilnResult r = c.create(h, owner, &s, session, 0, "");
    if (rc) *rc = r;
    return r == KILN_OK ? h : 0;
}
KilnRenderSurfaceInfo info(const ksurf::Core& c, KilnHandle h, KilnResult* rc = nullptr) {
    KilnRenderSurfaceInfo i{};
    i.size = sizeof i;
    const KilnResult r = c.info(h, &i);
    if (rc) *rc = r;
    return i;
}
bool near(float a, float b, float eps = 1e-4f) { return std::fabs(a - b) <= eps * std::max(1.0f, std::fabs(b)); }

void request_checks() {
    ksurf::Desc d;
    KilnRenderSurface s = surface();
    CHECK(ksurf::read_surface(&s, &d) == KILN_OK);
    CHECK(ksurf::read_surface(nullptr, &d) == KILN_ERR_INVALID_ARGUMENT);
    auto bad = [&](auto edit) {
        KilnRenderSurface b = surface();
        edit(b);
        return ksurf::read_surface(&b, &d) == KILN_ERR_INVALID_ARGUMENT;
    };
    CHECK(bad([](KilnRenderSurface& b) { b.size = sizeof b - 8; }));
    CHECK(bad([](KilnRenderSurface& b) { b.flags = 2; }));
    CHECK(bad([](KilnRenderSurface& b) { b.depth_mode = 3; }));
    CHECK(bad([](KilnRenderSurface& b) { b.center[1] = std::numeric_limits<double>::infinity(); }));
    CHECK(bad([](KilnRenderSurface& b) { b.center[0] = 2e9; }));
    CHECK(bad([](KilnRenderSurface& b) { b.right[0] = 0; }));
    CHECK(bad([](KilnRenderSurface& b) { b.up[0] = kNan; }));
    CHECK(bad([](KilnRenderSurface& b) { b.up[0] = 3, b.up[1] = 0; }));  // parallel to right
    CHECK(bad([](KilnRenderSurface& b) { b.width = 0; }));
    CHECK(bad([](KilnRenderSurface& b) { b.height = -1; }));
    CHECK(bad([](KilnRenderSurface& b) { b.width = 70000; }));
    CHECK(bad([](KilnRenderSurface& b) { b.height = kNan; }));
    CHECK(bad([](KilnRenderSurface& b) { b.texture = 0; }));
    CHECK(bad([](KilnRenderSurface& b) { b.tint[3] = 1.5f; }));
    CHECK(bad([](KilnRenderSurface& b) { b.tint[0] = -0.1f; }));
    CHECK(bad([](KilnRenderSurface& b) { b.uv[2] = kNan; }));
    CHECK(bad([](KilnRenderSurface& b) { b.depth_bias = -1; }));
    CHECK(bad([](KilnRenderSurface& b) { b.depth_bias_rel = 2; }));
    // right and up are made unit length; the rest is kept as given
    s.right[0] = 4;
    s.up[1] = 0.5f;
    s.up[2] = 0.5f;
    s.priority = -3;
    s.flags = KILN_RENDER_SURFACE_HIDDEN;
    s.depth_mode = KILN_RENDER_DEPTH_PLAIN;
    CHECK(ksurf::read_surface(&s, &d) == KILN_OK);
    CHECK(near(d.right[0], 1) && d.right[1] == 0 && d.right[2] == 0);
    CHECK(near(d.up[1], 0.70710677f) && near(d.up[2], 0.70710677f));
    CHECK(d.priority == -3 && d.flags == KILN_RENDER_SURFACE_HIDDEN && d.depth_mode == KILN_RENDER_DEPTH_PLAIN);
    // the corners: top left, top right, bottom left, bottom right (the shader's order)
    s = surface();
    s.width = 4;
    s.height = 2;
    CHECK(ksurf::read_surface(&s, &d) == KILN_OK);
    float c[4][3];
    ksurf::corners(d, c);
    CHECK(c[0][0] == -2 && c[0][1] == 1 && c[1][0] == 2 && c[1][1] == 1);
    CHECK(c[2][0] == -2 && c[2][1] == -1 && c[3][0] == 2 && c[3][1] == -1);
    CHECK(c[0][2] == 0 && c[3][2] == 0);
}

void record_checks() {
    ksurf::Core c;
    KilnResult rc;
    const KilnHandle a = make(c, 1, surface(), &rc);
    CHECK(rc == KILN_OK && a);
    KilnRenderSurfaceInfo i = info(c, a, &rc);
    CHECK(rc == KILN_OK && i.state == KILN_RENDER_SURFACE_LIVE && i.reason == KILN_RENDER_SURFACE_OK &&
          i.why_not == KILN_RENDER_SURFACE_SHOWN_WAITING && i.frame == 0 && i.detail[0] == 0);
    KilnRenderSurfaceInfo shortinfo{};
    shortinfo.size = 8;
    CHECK(c.info(a, &shortinfo) == KILN_ERR_INVALID_ARGUMENT);
    info(c, 12345, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND);
    // a bad request makes nothing
    KilnRenderSurface badr = surface();
    badr.width = 0;
    CHECK(c.create(++g_next, 1, &badr, 1, 0, "") == KILN_ERR_INVALID_ARGUMENT && !c.find(g_next));
    // replaces: same owner, live; the old one ends in the same step
    KilnRenderSurface r = surface();
    r.replaces = a;
    const KilnHandle b = make(c, 2, r, &rc);  // another owner's surface: not found, nothing changes
    CHECK(rc == KILN_ERR_NOT_FOUND && !b && info(c, a).state == KILN_RENDER_SURFACE_LIVE);
    const KilnHandle a2 = make(c, 1, r, &rc);
    CHECK(rc == KILN_OK && a2);
    i = info(c, a);
    CHECK(i.state == KILN_RENDER_SURFACE_ENDED && i.reason == KILN_RENDER_SURFACE_REPLACED && i.why_not == KILN_RENDER_SURFACE_SHOWN_ENDED);
    CHECK(info(c, a2).state == KILN_RENDER_SURFACE_LIVE && c.live_count() == 1);
    make(c, 1, r, &rc);  // `a` ended: no longer replaceable
    CHECK(rc == KILN_ERR_NOT_FOUND && c.live_count() == 1);
    r.replaces = 4242;
    make(c, 1, r, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND);
    // release: ends once (idempotent), unknown: not found
    CHECK(c.release(a2) == KILN_OK && info(c, a2).reason == KILN_RENDER_SURFACE_RELEASED);
    CHECK(c.release(a2) == KILN_OK && info(c, a2).reason == KILN_RENDER_SURFACE_RELEASED);
    CHECK(c.release(4243) == KILN_ERR_NOT_FOUND);
    // a refused record (surfaces do not draw here) is kept as UNAVAILABLE and never drawn
    const KilnRenderSurface s = surface();
    const KilnHandle u = ++g_next;
    CHECK(c.create(u, 3, &s, 1, KILN_RENDER_SURFACE_OVERLAY_OFF, "Kiln's overlay does not draw in this session: off") == KILN_OK);
    i = info(c, u);
    CHECK(i.state == KILN_RENDER_SURFACE_UNAVAILABLE && i.reason == KILN_RENDER_SURFACE_OVERLAY_OFF && std::strstr(i.detail, "overlay"));
    CHECK(c.plan(frame_in()).draws.empty() && c.shown_count() == 0);
    // the owner's end, then clear forgets every record of it
    const KilnHandle o1 = make(c, 5, surface()), o2 = make(c, 5, surface());
    const KilnHandle other = make(c, 6, surface());
    c.owner_retired(5);
    CHECK(info(c, o1).reason == KILN_RENDER_SURFACE_OWNER && info(c, o2).state == KILN_RENDER_SURFACE_ENDED);
    CHECK(info(c, other).state == KILN_RENDER_SURFACE_LIVE);
    c.clear(5);
    info(c, o1, &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND && c.find(other));
    // the oldest ended records of an owner go past kEndedKept
    ksurf::Core e;
    std::vector<KilnHandle> made;
    for (size_t n = 0; n < ksurf::kEndedKept + 3; ++n) {
        made.push_back(make(e, 8, surface()));
        e.release(made.back());
    }
    info(e, made[0], &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND);
    info(e, made[2], &rc);
    CHECK(rc == KILN_ERR_NOT_FOUND);
    info(e, made[3], &rc);
    CHECK(rc == KILN_OK);
    info(e, made.back(), &rc);
    CHECK(rc == KILN_OK && e.size() == ksurf::kEndedKept);
}

void world_checks() {
    ksurf::Core c;
    const KilnHandle menu = make(c, 1, surface(), nullptr, 0);  // made with no world (a menu)
    const KilnHandle a = make(c, 1, surface(), nullptr, 4);     // made in world 4
    c.world(4, true);                                           // world 4 starts: the menu's surface takes it
    CHECK(info(c, menu).state == KILN_RENDER_SURFACE_LIVE && info(c, a).state == KILN_RENDER_SURFACE_LIVE);
    c.world(4, false);  // world 4 stops: both end
    CHECK(info(c, menu).reason == KILN_RENDER_SURFACE_WORLD && info(c, a).reason == KILN_RENDER_SURFACE_WORLD);
    // menu -> host A -> menu -> join B: a surface of A ends when B starts
    const KilnHandle in_a = make(c, 1, surface(), nullptr, 7);
    c.world(9, true);
    CHECK(info(c, in_a).reason == KILN_RENDER_SURFACE_WORLD && std::strstr(info(c, in_a).detail, "world"));
    const KilnHandle in_b = make(c, 1, surface(), nullptr, 9);
    c.world(7, false);  // another world's stop leaves B's surface
    CHECK(info(c, in_b).state == KILN_RENDER_SURFACE_LIVE);
}

void plan_checks() {
    ksurf::Core c;
    KilnRenderSurface s = surface();
    s.priority = 5;
    const KilnHandle top = make(c, 1, s);
    s.priority = -1;
    const KilnHandle bottom = make(c, 2, s);
    s.priority = 5;
    const KilnHandle top2 = make(c, 1, s);
    ksurf::Plan p = c.plan(frame_in());
    CHECK(p.draws.size() == 3 && p.draws[0].handle == bottom && p.draws[1].handle == top && p.draws[2].handle == top2);
    CHECK(p.depth_wanted && p.draws[0].test && p.draws[0].texture == 77);
    // the clip-space corners: a 2 x 2 m surface 10 m ahead, square pixels' aspect from 1920 x 1080
    const ksurf::Draw& d = p.draws[0];
    const float sy = 1.0f / std::tan(1.5707964f * 0.5f), sx = sy * 1080.0f / 1920.0f;
    CHECK(near(d.clip[0][0], -1 * sx) && near(d.clip[0][1], -1 * sy) && near(d.clip[0][3], 10) && near(d.clip[0][2], 9.9f));
    CHECK(near(d.clip[3][0], 1 * sx) && near(d.clip[3][1], 1 * sy) && near(d.clip[3][3], 10));
    CHECK(std::memcmp(d.tint, s.tint, sizeof d.tint) == 0 && d.uv[0] == 1 && d.uv[1] == 1 && d.uv[2] == 0);
    c.drawn(p, 41, {{top2, KILN_RENDER_SURFACE_SHOWN_NO_TEXTURE}});
    KilnRenderSurfaceInfo i = info(c, top);
    CHECK(i.why_not == KILN_RENDER_SURFACE_SHOWN && i.frame == 41 && i.tested == 1 && i.detail[0] == 0);
    i = info(c, top2);
    CHECK(i.why_not == KILN_RENDER_SURFACE_SHOWN_NO_TEXTURE && i.frame == 0 && std::strstr(i.detail, "render texture"));

    // no depth this frame: TESTED is omitted with a reason, TESTED_OR_PLAIN draws untested, PLAIN as always
    ksurf::Core m;
    KilnRenderSurface t = surface();
    const KilnHandle tested = make(m, 1, t);
    t.depth_mode = KILN_RENDER_DEPTH_TESTED_OR_PLAIN;
    const KilnHandle either = make(m, 1, t);
    t.depth_mode = KILN_RENDER_DEPTH_PLAIN;
    const KilnHandle plain = make(m, 1, t);
    p = m.plan(frame_in(false));
    CHECK(p.draws.size() == 2 && p.draws[0].handle == either && !p.draws[0].test && p.draws[1].handle == plain && !p.draws[1].test);
    CHECK(p.skipped.size() == 1 && p.skipped[0].first == tested && p.skipped[0].second == KILN_RENDER_SURFACE_SHOWN_NO_DEPTH);
    m.drawn(p, 50, {});
    CHECK(info(m, tested).why_not == KILN_RENDER_SURFACE_SHOWN_NO_DEPTH && std::strstr(info(m, tested).detail, "depth"));
    CHECK(info(m, either).why_not == KILN_RENDER_SURFACE_SHOWN && info(m, either).tested == 0 && info(m, either).frame == 50);
    p = m.plan(frame_in(true));
    CHECK(p.draws.size() == 3 && p.draws[0].test && p.draws[1].test && !p.draws[2].test);
    // only PLAIN surfaces: no depth wanted (the tap idles)
    ksurf::Core q;
    make(q, 1, t);
    CHECK(!q.depth_wanted() && !q.plan(frame_in()).depth_wanted);

    // no camera
    ksurf::FrameIn nocam = frame_in();
    nocam.camera = false;
    p = m.plan(nocam);
    CHECK(p.draws.empty() && p.skipped.size() == 3 && p.skipped[0].second == KILN_RENDER_SURFACE_SHOWN_NO_CAMERA);
    // hidden: kept, not drawn, not counted for the overlay's demand
    ksurf::Core h;
    KilnRenderSurface hs = surface();
    hs.flags = KILN_RENDER_SURFACE_HIDDEN;
    const KilnHandle hidden = make(h, 1, hs);
    p = h.plan(frame_in());
    CHECK(p.draws.empty() && p.skipped.size() == 1 && p.skipped[0].second == KILN_RENDER_SURFACE_SHOWN_HIDDEN);
    CHECK(h.shown_count() == 0 && h.live_count() == 1 && !h.depth_wanted());
    h.drawn(p, 3, {});
    CHECK(info(h, hidden).why_not == KILN_RENDER_SURFACE_SHOWN_HIDDEN);

    // out of view: behind the camera, beside it; partly in view is drawn (the near plane clips the rest)
    ksurf::Core v;
    const KilnHandle behind = make(v, 1, surface(-10));
    KilnRenderSurface side = surface(10);
    side.center[0] = 100;
    const KilnHandle beside = make(v, 1, side);
    KilnRenderSurface across = surface(0);  // straddles the camera plane: part of it is ahead
    across.right[0] = 0, across.right[2] = 1;
    across.width = 20;
    const KilnHandle straddle = make(v, 1, across);
    p = v.plan(frame_in());
    CHECK(p.draws.size() == 1 && p.draws[0].handle == straddle);
    v.drawn(p, 9, {});
    CHECK(info(v, behind).why_not == KILN_RENDER_SURFACE_SHOWN_OUT_OF_VIEW && info(v, beside).why_not == KILN_RENDER_SURFACE_SHOWN_OUT_OF_VIEW);
    // a camera whose values are not finite: nothing is drawn
    ksurf::FrameIn broken = frame_in();
    broken.cam.fov_y = kNan;
    CHECK(v.plan(broken).draws.empty());
    // an ended surface is never planned and keeps answering ENDED
    v.release(straddle);
    CHECK(v.plan(frame_in()).draws.empty() && info(v, straddle).why_not == KILN_RENDER_SURFACE_SHOWN_ENDED);
}

void row_checks() {
    kfaces::Backend b;
    char why[128];
    b.client = false;
    CHECK(ksurf::refusal(b, why) == KILN_RENDER_SURFACE_NO_BACKEND && std::strstr(why, "client"));
    kfaces::CapRow r = ksurf::pass_row(b);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_WRONG_SIDE);
    b.client = true;
    b.overlay = 2;
    std::strcpy(b.overlay_why, "the drawing is off (kiln.json)");
    CHECK(ksurf::refusal(b, why) == KILN_RENDER_SURFACE_OVERLAY_OFF && std::strstr(why, "kiln.json"));
    r = ksurf::pass_row(b);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_FAULTED && std::strstr(r.text, "kiln.json"));
    b.overlay = 0;
    CHECK(ksurf::refusal(b, why) == KILN_RENDER_SURFACE_OK);  // not drawing yet: made live, drawn once it does
    r = ksurf::pass_row(b);
    CHECK(r.state == KILN_CAP_PENDING && r.reason == KILN_CAP_REASON_SESSION);
    b.overlay = 1;
    r = ksurf::pass_row(b);
    CHECK(r.state == KILN_CAP_AVAILABLE && r.reason == KILN_CAP_REASON_NONE);
    // the depth row: the pass first, then the depth world faces read
    kfaces::DepthState ds;
    ds.feature = true;
    r = ksurf::depth_row(b, ds);
    CHECK(r.state == KILN_CAP_AVAILABLE);
    ds.feature = false;
    r = ksurf::depth_row(b, ds);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_SYMBOL_MISSING && std::strstr(r.text, "TESTED surfaces"));
    ds.feature = true;
    ds.faulted = true;
    std::strcpy(ds.why, "a fault inside the depth tap");
    r = ksurf::depth_row(b, ds);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_FAULTED && std::strstr(r.text, "fault"));
    b.overlay = 0;
    CHECK(ksurf::depth_row(b, ds).state == KILN_CAP_PENDING);
    b.client = false;
    CHECK(ksurf::depth_row(b, ds).reason == KILN_CAP_REASON_WRONG_SIDE);
}

static void wall_patch() {
    ksurf::Desc d;
    auto s = surface();
    CHECK(ksurf::read_surface(&s, &d) == KILN_OK);
    auto frame = frame_in();
    ksurf::Patch patch;
    CHECK(ksurf::project_patch(d, frame, 960, 540, 0, 0, &patch));
    constexpr float n = 0.1f, f = 100.0f;
    float samples[ksurf::kSamples]{};
    auto read = [&] { return ksurf::fit_patch(patch, n, f, samples); };
    CHECK(read().state == KILN_RENDER_PROBE_MISS);
    samples[0] = 0.5f;
    CHECK(read().state == KILN_RENDER_PROBE_UNKNOWN && read().detail[0]);
    auto depth = [&](double z) { return static_cast<float>(n * (f / z - 1) / (f - n)); };
    // A slope across the picture (z + 0.25 x = 10). Sample centres are on the depth grid, not the display grid.
    for (size_t i = 0; i < ksurf::kSamples; ++i)
        samples[i] = depth(10 / (1 + 0.25 * patch.points[i].x));
    auto r = read();
    CHECK(r.state == KILN_RENDER_PROBE_HIT && std::abs(r.position[2] - 10) < 0.001 && std::abs(r.distance - 10) < 0.001);
    CHECK(std::abs(r.normal[0] + 0.242536) < 0.001 && std::abs(r.normal[2] + 0.970143) < 0.001);
    CHECK(r.protrusion < 0.001 && r.bias > 0.2);
    // A tilted wall seen through two opposite phases of the depth copy. The centre ray still hits at 10 m.
    for (float j : {-0.375f, 0.375f}) {
        CHECK(ksurf::project_patch(d, frame, 960, 540, j, -j, &patch));
        const auto& centre = patch.points[ksurf::kSamples / 2];
        CHECK(centre.u == (j < 0 ? 479 : 480) && centre.v == (j < 0 ? 270 : 269));
        for (size_t i = 0; i < ksurf::kSamples; ++i) {
            const auto& p = patch.points[i];
            const double x = (p.u + 0.5 - j - 480) / 270;
            const double y = (270 - (p.v + 0.5 + j)) / 270;
            samples[i] = depth(10 / (1 + 0.5 * x + 0.25 * y));
        }
        r = read();
        CHECK(r.state == KILN_RENDER_PROBE_HIT && std::abs(r.distance - 10) < 0.001 && r.protrusion < 0.001);
    }
    // The rectangle fits, but the shifted corner lies just beyond the first or last depth texel.
    for (int sign : {-1, 1}) {
        auto edge = d;
        edge.center[0] = sign * (479.875 / 27 - 1);
        edge.center[1] = -sign * (269.875 / 27 - 1);
        CHECK(ksurf::project_patch(edge, frame, 960, 540, sign * 0.5, sign * 0.5, &patch));
        const auto& corner = patch.points[sign < 0 ? ksurf::kSamples - ksurf::kGrid : ksurf::kGrid - 1];
        CHECK(corner.u == (sign < 0 ? 0 : 959) && corner.v == (sign < 0 ? 0 : 539));
    }
    CHECK(ksurf::project_patch(d, frame, 960, 540, 0, 0, &patch));
    for (float& v : samples) v = depth(10);
    samples[ksurf::kSamples - 1] = depth(9.83);
    r = read();
    CHECK(r.state == KILN_RENDER_PROBE_HIT && std::abs(r.protrusion - 0.17) < 0.005 && std::abs(r.bias - 0.17) < 0.001);
    samples[12] = kNan;
    CHECK(read().state == KILN_RENDER_PROBE_UNKNOWN);
    d.center[0] = 18;
    CHECK(!ksurf::project_patch(d, frame, 960, 540, 0, 0, &patch));  // part of the rectangle is outside the view
    frame.cam.pos[0] = 8;
    frame.cam.rot[1] = frame.cam.rot[3] = std::sqrt(0.5f);
    d.center[2] = 0;
    d.right[0] = 0, d.right[2] = -1;
    CHECK(ksurf::project_patch(d, frame, 960, 540, 0, 0, &patch));
    for (float& v : samples) v = depth(10);
    r = read();
    CHECK(r.state == KILN_RENDER_PROBE_HIT && std::abs(r.position[0] - 18) < 0.001 && r.normal[0] < -0.999);
}
}  // namespace

static void light_pass() {
    ksurf::Core c;
    KilnRenderLitSurface s{surface(), 129};
    CHECK(sizeof(s) == 136);
    s.base.flags = KILN_RENDER_SURFACE_LIGHT;
    CHECK(!make(c, 1, s.base));  // no tail
    s.base.size = sizeof s;
    const auto h = make(c, 1, s.base);
    CHECK(h);
    auto plan = c.plan(frame_in());
    CHECK(plan.draws.size() == 1 && plan.draws[0].light == 129);
    if (plan.draws.empty()) return;
    auto& d = plan.draws[0];
    d.meter.brightness = 128;
    d.tint[0] = 0.5f, d.tint[3] = 0.4f;
    d.dim();
    CHECK(near(d.tint[0], 64.f / 255) && near(d.tint[2], 128.f / 255) && near(d.tint[3], 0.4f));
    c.drawn(plan, 5, {});
    CHECK(info(c, h).reserved == 129 && c.plan(frame_in()).draws.front().meter.brightness == 128);
    // an update goes on with the estimate it had; under another light it has none yet
    KilnRenderLitSurface next = s;
    next.base.replaces = h;
    const auto updated = make(c, 1, next.base);
    CHECK(updated && info(c, updated).reserved == 129 && c.plan(frame_in()).draws.front().meter.brightness == 128);
    KilnRenderLitSurface other = s;
    other.light = 130;
    other.base.replaces = updated;
    const auto elsewhere = make(c, 1, other.base);
    CHECK(elsewhere && info(c, elsewhere).reserved == 0);
    c.release(elsewhere);
    const auto dark = make(c, 1, s.base);
    plan = c.plan(frame_in());
    CHECK(dark && plan.draws.size() == 1);
    if (plan.draws.empty()) return;
    plan.draws[0].meter.brightness = 0;
    c.drawn(plan, 6, {});
    CHECK(info(c, dark).reserved == 1);
    plan.draws[0].meter = {};
    c.drawn(plan, 7, {});
    CHECK(info(c, dark).reserved == 0);

    // a picture that has its own colours at half the light: 2 x the estimate, never above the picture itself
    s.base.tint[0] = s.base.tint[1] = s.base.tint[2] = 2;
    const auto gain = make(c, 1, s.base);
    CHECK(gain);
    plan = c.plan(frame_in());
    for (auto& g : plan.draws) {
        if (g.handle != gain) continue;
        auto dim = [&](int brightness) { auto x = g; x.meter.brightness = brightness; x.dim(); return x.tint[1]; };
        CHECK(near(dim(51), 0.4f) && near(dim(0), 0) && near(dim(200), 1) && near(dim(-1), 1));
    }
    s.base.tint[0] = 16.5f;
    CHECK(!make(c, 1, s.base));
    s.base.tint[0] = 1, s.base.tint[3] = 2;
    CHECK(!make(c, 1, s.base));  // the alpha stays 0..1
    KilnRenderSurface plain = surface();
    plain.tint[0] = 2;
    CHECK(!make(c, 1, plain));  // and so does everything without a light
}

int main() {
    light_pass();
    request_checks();
    record_checks();
    world_checks();
    plan_checks();
    row_checks();
    wall_patch();
    std::printf("scene surfaces: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
