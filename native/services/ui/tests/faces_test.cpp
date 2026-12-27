// SPDX-License-Identifier: MIT
// kiln.render v7's world faces, the pure core (faces_core.h, 0.2.0-dev.32.16): argument checks, limits and refusals, the
// ends (release, owner, world), batching into draws, the per-frame face budget, the view culling, the back-face and depth
// math the shaders mirror, rings (their options, records, bounds and what they say when they cannot draw), the depth tap's
// command and layout checks, the capability rows. Linux host only: no game, GPU or Wine.
#include <cmath>
#include <cstdio>
#include <cstring>
#include <vector>
#include "../faces_core.h"

static int checks = 0, failures = 0;
#define CHECK(x) do { ++checks; if (!(x)) { ++failures; std::printf("FAIL line %d: %s\n", __LINE__, #x); } } while (0)

namespace {
KilnHandle g_next = 7000;

kfaces::Backend drawing() {
    kfaces::Backend b;
    b.overlay = 1;
    return b;
}
KilnRenderFaceBatch batch_desc(double x = 0, double y = 0, double z = 0) {
    KilnRenderFaceBatch b{};
    b.size = sizeof b;
    b.origin[0] = x;
    b.origin[1] = y;
    b.origin[2] = z;
    b.depth_mode = KILN_RENDER_DEPTH_TESTED_OR_PLAIN;
    b.depth_bias = 0.05f;
    return b;
}
KilnRenderFace face(float x, float y, float z, uint32_t rgba = 0x30C030A0u) {
    KilnRenderFace f{};
    f.corner[0] = x;
    f.corner[1] = y;
    f.corner[2] = z;
    f.edge_u[0] = 1;  // a 1 m square in the x-y plane, facing -z (cross(u, v) = (0, 0, 1) points away from a camera at -z)
    f.edge_v[1] = 1;
    f.rgba = rgba;
    return f;
}
std::vector<KilnRenderFace> faces(uint32_t n, float z = 10) {
    std::vector<KilnRenderFace> v;
    for (uint32_t i = 0; i < n; ++i) v.push_back(face(static_cast<float>(i % 7) - 3.0f, static_cast<float>(i % 5) - 2.0f, z));
    return v;
}
KilnHandle make(kfaces::Core& core, KilnOwner owner, const std::vector<KilnRenderFace>& f, const kfaces::Backend& b,
                KilnRenderFaceBatch d = batch_desc(), uint32_t session = 1) {
    kfaces::Options o;
    CHECK(kfaces::read_options(&d, &o) == KILN_OK);
    KilnHandle h = 0;
    CHECK(core.create(++g_next, owner, o, f.data(), static_cast<uint32_t>(f.size()), session, b, &h) == KILN_OK);
    return h;
}
KilnRenderFaceInfo info_of(const kfaces::Core& core, KilnHandle h) {
    KilnRenderFaceInfo i{};
    i.size = sizeof i;
    CHECK(core.info(h, &i) == KILN_OK);
    return i;
}
// A camera at the origin looking along +z (identity rotation), 60 degrees, 1920x1080.
kfaces::FrameIn frame_in(bool depth = true) {
    kfaces::FrameIn in;
    in.camera = true;
    in.cam = krender::Camera{{0, 0, 0}, {0, 0, 0, 1}, krender::fov_radians(60.0f), 0.1f};
    in.width = 1920;
    in.height = 1080;
    in.depth = depth;
    return in;
}
const kfaces::Draw* draw_of(const kfaces::Plan& p, KilnHandle h) {
    for (const kfaces::Draw& d : p.draws)
        if (d.handle == h) return &d;
    return nullptr;
}
}  // namespace

static void abi_layout() {
    CHECK(sizeof(KilnRenderFace) == 40);
    CHECK(sizeof(KilnRenderFaceBatch) == 64);
    CHECK(offsetof(KilnRenderFaceBatch, origin) == 8 && offsetof(KilnRenderFaceBatch, depth_mode) == 32 &&
          offsetof(KilnRenderFaceBatch, priority) == 48);
    CHECK(sizeof(KilnRenderFaceInfo) == 176 && offsetof(KilnRenderFaceInfo, frame) == 40 && offsetof(KilnRenderFaceInfo, detail) == 48);
    CHECK(sizeof(KilnRenderFacesStatus) == 312 && offsetof(KilnRenderFacesStatus, depth_frames) == 40 &&
          offsetof(KilnRenderFacesStatus, detail) == 56 && offsetof(KilnRenderFacesStatus, depth_detail) == 184);
    CHECK(offsetof(KilnRenderApi, faces_create) == 248 && offsetof(KilnRenderApi, faces_status) == 296);  // v7 ends at 304
    CHECK(KILN_RENDER_VERSION >= 7u);  // v8 (0.2.0-dev.32.17) appends the GPU frame clock after them (gpu_frames_test.cpp)
}

static void arguments() {
    kfaces::Options o;
    KilnRenderFaceBatch d = batch_desc(1e6, 50, -2e6);
    CHECK(kfaces::read_options(&d, &o) == KILN_OK);
    CHECK(o.origin[0] == 1e6 && o.origin[2] == -2e6 && o.depth_mode == KILN_RENDER_DEPTH_TESTED_OR_PLAIN && o.depth_bias == 0.05f);
    CHECK(kfaces::read_options(nullptr, &o) == KILN_ERR_INVALID_ARGUMENT);
    d = batch_desc();
    d.size = 32;  // short
    CHECK(kfaces::read_options(&d, &o) == KILN_ERR_INVALID_ARGUMENT);
    d = batch_desc();
    d.flags = 8;  // unknown flag
    CHECK(kfaces::read_options(&d, &o) == KILN_ERR_INVALID_ARGUMENT);
    d = batch_desc();
    d.depth_mode = 3;
    CHECK(kfaces::read_options(&d, &o) == KILN_ERR_INVALID_ARGUMENT);
    d = batch_desc();
    d.occluded_alpha = 1.5f;
    CHECK(kfaces::read_options(&d, &o) == KILN_ERR_INVALID_ARGUMENT);
    d = batch_desc();
    d.depth_bias = -1;
    CHECK(kfaces::read_options(&d, &o) == KILN_ERR_INVALID_ARGUMENT);
    d = batch_desc();
    d.depth_bias_rel = NAN;
    CHECK(kfaces::read_options(&d, &o) == KILN_ERR_INVALID_ARGUMENT);
    d = batch_desc();
    d.origin[1] = INFINITY;
    CHECK(kfaces::read_options(&d, &o) == KILN_ERR_INVALID_ARGUMENT);
    d = batch_desc();
    d.reserved[2] = 1;
    CHECK(kfaces::read_options(&d, &o) == KILN_ERR_INVALID_ARGUMENT);

    std::vector<KilnRenderFace> f = faces(3);
    CHECK(kfaces::valid_faces(f.data(), 3));
    CHECK(kfaces::valid_faces(nullptr, 0));
    CHECK(!kfaces::valid_faces(nullptr, 1));
    f[1].edge_v[2] = NAN;
    CHECK(!kfaces::valid_faces(f.data(), 3));
    f = faces(3);
    f[2].corner[0] = 1e6f;  // beyond the span a batch may have around its origin
    CHECK(!kfaces::valid_faces(f.data(), 3));
    CHECK(!kfaces::valid_faces(f.data(), kfaces::kBatchFaces + 1));

    kfaces::Core core;
    KilnHandle h = 0;
    kfaces::Options ok;
    d = batch_desc();
    CHECK(kfaces::read_options(&d, &ok) == KILN_OK);
    f = faces(3);
    f[0].corner[1] = NAN;
    CHECK(core.create(++g_next, 1, ok, f.data(), 3, 1, drawing(), &h) == KILN_ERR_INVALID_ARGUMENT && h == 0);
    CHECK(core.create(++g_next, 1, ok, nullptr, 0, 1, drawing(), nullptr) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(core.create(++g_next, 1, ok, nullptr, 0, 1, drawing(), &h) == KILN_OK && h != 0);  // an empty batch is fine
    CHECK(info_of(core, h).state == KILN_RENDER_FACES_LIVE && info_of(core, h).faces == 0);
    KilnRenderFaceInfo i{};
    i.size = 8;
    CHECK(core.info(h, &i) == KILN_ERR_INVALID_ARGUMENT);
    i.size = sizeof i;
    CHECK(core.info(424242, &i) == KILN_ERR_NOT_FOUND);
}

static void limits_and_refusals() {
    kfaces::Core core;
    // the overlay off for the session: a handle that says why
    kfaces::Backend off = drawing();
    off.overlay = 2;
    std::snprintf(off.overlay_why, sizeof off.overlay_why, "the player turned it off");
    const KilnHandle u = make(core, 1, faces(4), off);
    KilnRenderFaceInfo i = info_of(core, u);
    CHECK(i.state == KILN_RENDER_FACES_UNAVAILABLE && i.reason == KILN_RENDER_FACES_OVERLAY_OFF && std::strstr(i.detail, "turned it off"));
    // a server
    kfaces::Backend server;
    server.client = false;
    const KilnHandle s = make(core, 1, faces(4), server);
    CHECK(info_of(core, s).state == KILN_RENDER_FACES_UNAVAILABLE && info_of(core, s).reason == KILN_RENDER_FACES_NO_BACKEND);
    CHECK(core.counts().batches == 0);  // neither counts against the budgets

    // per owner: 64 live batches
    for (uint32_t n = 0; n < kfaces::kOwnerBatches; ++n) make(core, 2, faces(1), drawing());
    const KilnHandle over = make(core, 2, faces(1), drawing());
    i = info_of(core, over);
    CHECK(i.state == KILN_RENDER_FACES_FAILED && i.reason == KILN_RENDER_FACES_OWNER_LIMIT && i.faces == 0);
    CHECK(make(core, 3, faces(1), drawing()) && info_of(core, g_next).state == KILN_RENDER_FACES_LIVE);  // another owner may

    // faces per owner: 262,144
    kfaces::Core c2;
    const std::vector<KilnRenderFace> big = faces(kfaces::kBatchFaces);
    const KilnHandle a = make(c2, 5, big, drawing());
    const KilnHandle b = make(c2, 5, big, drawing());
    CHECK(info_of(c2, a).state == KILN_RENDER_FACES_LIVE && info_of(c2, b).state == KILN_RENDER_FACES_LIVE);
    const KilnHandle c = make(c2, 5, faces(1), drawing());
    CHECK(info_of(c2, c).state == KILN_RENDER_FACES_FAILED && info_of(c2, c).reason == KILN_RENDER_FACES_FACE_LIMIT);
    // replacing faces counts the new set instead of the old one; a set over the limit is refused and the old one stays
    CHECK(c2.set_faces(a, big.data(), static_cast<uint32_t>(big.size())) == KILN_OK);
    CHECK(c2.release(b) == KILN_OK);
    const std::vector<KilnRenderFace> small = faces(10);
    CHECK(c2.set_faces(a, small.data(), 10) == KILN_OK && info_of(c2, a).faces == 10 && info_of(c2, a).version == 2);
    const KilnHandle d2 = make(c2, 5, big, drawing());
    const KilnHandle e2 = make(c2, 5, faces(100), drawing());
    CHECK(info_of(c2, d2).state == KILN_RENDER_FACES_LIVE && info_of(c2, e2).state == KILN_RENDER_FACES_LIVE);
    CHECK(c2.counts().faces == 10 + kfaces::kBatchFaces + 100);
    CHECK(c2.set_faces(a, big.data(), static_cast<uint32_t>(big.size())) == KILN_ERR_UNAVAILABLE);  // 262,244 > 262,144
    i = info_of(c2, a);
    CHECK(i.state == KILN_RENDER_FACES_LIVE && i.faces == 10 && i.refusal == KILN_RENDER_FACES_FACE_LIMIT);
    CHECK(c2.set_faces(a, small.data(), 5) == KILN_OK && info_of(c2, a).refusal == KILN_RENDER_FACES_OK);

    // total: 512 batches over 8 owners
    kfaces::Core c3;
    for (KilnOwner o = 10; o < 18; ++o)
        for (uint32_t n = 0; n < kfaces::kOwnerBatches; ++n) make(c3, o, faces(1), drawing());
    CHECK(c3.counts().batches == kfaces::kTotalBatches);
    const KilnHandle t = make(c3, 99, faces(1), drawing());
    CHECK(info_of(c3, t).state == KILN_RENDER_FACES_FAILED && info_of(c3, t).reason == KILN_RENDER_FACES_TOTAL_LIMIT);
}

static void ends() {
    kfaces::Core core;
    const KilnHandle a = make(core, 1, faces(3), drawing());
    const KilnHandle b = make(core, 1, faces(3), drawing());
    const KilnHandle c = make(core, 2, faces(3), drawing());
    CHECK(core.release(a) == KILN_OK && core.release(a) == KILN_OK);  // idempotent
    KilnRenderFaceInfo i = info_of(core, a);
    CHECK(i.state == KILN_RENDER_FACES_ENDED && i.reason == KILN_RENDER_FACES_RELEASED && i.faces == 0);
    const std::vector<KilnRenderFace> f = faces(2);
    CHECK(core.set_faces(a, f.data(), 2) == KILN_ERR_UNAVAILABLE);  // an ended batch takes nothing
    kfaces::Options o;
    KilnRenderFaceBatch d = batch_desc();
    kfaces::read_options(&d, &o);
    CHECK(core.set_options(a, o) == KILN_ERR_UNAVAILABLE);
    CHECK(core.set_faces(123456, f.data(), 2) == KILN_ERR_NOT_FOUND);
    // the owner retires: its batches end, others stay
    core.owner_retired(1);
    CHECK(info_of(core, b).state == KILN_RENDER_FACES_ENDED && info_of(core, b).reason == KILN_RENDER_FACES_OWNER);
    CHECK(info_of(core, c).state == KILN_RENDER_FACES_LIVE);
    // clear forgets the owner's ended handles and ends its live ones
    core.clear(1);
    KilnRenderFaceInfo gone{};
    gone.size = sizeof gone;
    CHECK(core.info(a, &gone) == KILN_ERR_NOT_FOUND && core.info(b, &gone) == KILN_ERR_NOT_FOUND);
    core.clear(2);
    CHECK(core.info(c, &gone) == KILN_ERR_NOT_FOUND && core.counts().batches == 0);

    // worlds: a batch made without a world takes the next one; another world ends it, so does its world's end
    kfaces::Core w;
    const KilnHandle menu = make(w, 1, faces(1), drawing(), batch_desc(), 0);
    const KilnHandle in1 = make(w, 1, faces(1), drawing(), batch_desc(), 1);
    w.world(1, true);
    CHECK(info_of(w, menu).state == KILN_RENDER_FACES_LIVE && info_of(w, in1).state == KILN_RENDER_FACES_LIVE);
    w.world(1, false);
    CHECK(info_of(w, menu).state == KILN_RENDER_FACES_ENDED && info_of(w, menu).reason == KILN_RENDER_FACES_WORLD);
    CHECK(info_of(w, in1).reason == KILN_RENDER_FACES_WORLD);
    const KilnHandle in2 = make(w, 1, faces(1), drawing(), batch_desc(), 2);
    w.world(3, true);
    CHECK(info_of(w, in2).state == KILN_RENDER_FACES_ENDED && info_of(w, in2).reason == KILN_RENDER_FACES_WORLD);
    CHECK(w.counts().batches == 0 && w.counts().faces == 0);

    // the ended records an owner keeps are capped (the oldest go)
    kfaces::Core k;
    std::vector<KilnHandle> made;
    for (size_t n = 0; n < kfaces::kEndedKept + 3; ++n) {
        made.push_back(make(k, 4, faces(1), drawing()));
        k.release(made.back());
    }
    CHECK(k.info(made[0], &gone) == KILN_ERR_NOT_FOUND && k.info(made.back(), &gone) == KILN_OK);
}

static void batching_and_budget() {
    kfaces::Core core;
    // three batches in view: priority first, then the older; the budget cuts the last one partly
    KilnRenderFaceBatch lo = batch_desc(), hi = batch_desc();
    hi.priority = 5;
    const KilnHandle a = make(core, 1, faces(60000), drawing(), lo);
    const KilnHandle b = make(core, 1, faces(60000), drawing(), hi);
    const KilnHandle c = make(core, 2, faces(60000), drawing(), lo);
    kfaces::Plan p = core.plan(frame_in());
    CHECK(p.faces == kfaces::kFrameFaces);
    const kfaces::Draw* db = draw_of(p, b);
    const kfaces::Draw* da = draw_of(p, a);
    const kfaces::Draw* dc = draw_of(p, c);
    CHECK(db && db->count == 60000 && da && da->count == 60000 && dc && dc->count == kfaces::kFrameFaces - 120000);
    // drawn in budget order reversed: the highest priority last (on top)
    CHECK(p.draws.size() == 3 && p.draws.back().handle == b);
    core.drawn(p, 42);
    KilnRenderFaceInfo i = info_of(core, c);
    CHECK(i.drawn == kfaces::kFrameFaces - 120000 && i.why_not == KILN_RENDER_FACES_SHOWN_BUDGET && i.frame == 42);
    CHECK(info_of(core, b).why_not == KILN_RENDER_FACES_SHOWN_ALL && info_of(core, b).drawn == 60000);
    // a fourth gets nothing at all
    const KilnHandle d = make(core, 3, faces(10), drawing(), lo);
    p = core.plan(frame_in());
    CHECK(!draw_of(p, d));
    core.drawn(p, 43);
    CHECK(info_of(core, d).drawn == 0 && info_of(core, d).why_not == KILN_RENDER_FACES_SHOWN_BUDGET);
    // a smaller budget (a caller's): the same order
    kfaces::FrameIn small = frame_in();
    small.budget = 1000;
    p = core.plan(small);
    CHECK(p.faces == 1000 && p.draws.size() == 1 && p.draws[0].handle == b && p.draws[0].count == 1000);

    // hidden, empty, untested without depth, tested without depth
    kfaces::Core k;
    KilnRenderFaceBatch hidden = batch_desc();
    hidden.flags = KILN_RENDER_FACES_HIDDEN;
    KilnRenderFaceBatch tested = batch_desc();
    tested.depth_mode = KILN_RENDER_DEPTH_TESTED;
    KilnRenderFaceBatch plain = batch_desc();
    plain.depth_mode = KILN_RENDER_DEPTH_PLAIN;
    const KilnHandle h = make(k, 1, faces(5), drawing(), hidden);
    const KilnHandle e = make(k, 1, {}, drawing());
    const KilnHandle t = make(k, 1, faces(5), drawing(), tested);
    const KilnHandle o = make(k, 1, faces(5), drawing());  // TESTED_OR_PLAIN
    const KilnHandle pl = make(k, 1, faces(5), drawing(), plain);
    p = k.plan(frame_in(false));
    CHECK(!draw_of(p, h) && !draw_of(p, e) && !draw_of(p, t));
    CHECK(draw_of(p, o) && !draw_of(p, o)->test && draw_of(p, pl) && !draw_of(p, pl)->test);
    k.drawn(p, 7);
    CHECK(info_of(k, h).why_not == KILN_RENDER_FACES_SHOWN_HIDDEN && info_of(k, e).why_not == KILN_RENDER_FACES_SHOWN_EMPTY);
    CHECK(info_of(k, t).why_not == KILN_RENDER_FACES_SHOWN_NO_DEPTH && info_of(k, o).tested == 0);
    p = k.plan(frame_in(true));
    CHECK(draw_of(p, t) && draw_of(p, t)->test && draw_of(p, o) && draw_of(p, o)->test && !draw_of(p, pl)->test);
    k.drawn(p, 8);
    CHECK(info_of(k, t).tested == 1 && info_of(k, t).why_not == KILN_RENDER_FACES_SHOWN_ALL);
    // no camera: nothing draws
    kfaces::FrameIn nocam = frame_in();
    nocam.camera = false;
    p = k.plan(nocam);
    CHECK(p.draws.empty());
    k.drawn(p, 9);
    CHECK(info_of(k, o).why_not == KILN_RENDER_FACES_SHOWN_NO_CAMERA && info_of(k, o).drawn == 0 && info_of(k, o).frame == 8);
    // options replace in place: hiding takes it out of the next plan, and counts as a version
    KilnRenderFaceBatch now = batch_desc();
    now.flags = KILN_RENDER_FACES_HIDDEN;
    kfaces::Options opt;
    kfaces::read_options(&now, &opt);
    CHECK(k.set_options(o, opt) == KILN_OK && info_of(k, o).version == 1);
    CHECK(!draw_of(k.plan(frame_in()), o));
    // demand: whether the overlay has to draw frames for faces, and whether the depth is wanted
    CHECK(k.demand() == 2 && k.wants_depth());  // t and pl draw; h and o are hidden, e is empty; t is TESTED
    k.release(t);
    CHECK(!k.wants_depth());  // pl is PLAIN, the rest hidden or empty
}

static void culling() {
    kfaces::Core core;
    const KilnHandle front = make(core, 1, faces(10, 10), drawing());
    const KilnHandle behind = make(core, 1, faces(10, -10), drawing());
    const KilnHandle side = make(core, 1, faces(10, 10), drawing(), batch_desc(500, 0, 0));  // far to the right
    const KilnHandle far_ok = make(core, 1, faces(10, 0), drawing(), batch_desc(0, 0, 5000));  // far ahead: no far plane
    std::vector<KilnRenderFace> deep = {face(0, 0, -1)};
    deep[0].edge_v[1] = 0;
    deep[0].edge_v[2] = 2;  // from 1 m behind the camera to 1 m in front: across the near plane
    const KilnHandle straddle = make(core, 1, deep, drawing());
    kfaces::Plan p = core.plan(frame_in());
    CHECK(draw_of(p, front) && !draw_of(p, behind) && !draw_of(p, side) && draw_of(p, far_ok) && draw_of(p, straddle));
    core.drawn(p, 1);
    CHECK(info_of(core, behind).why_not == KILN_RENDER_FACES_SHOWN_OUT_OF_VIEW && info_of(core, side).why_not == KILN_RENDER_FACES_SHOWN_OUT_OF_VIEW);
    // turn round (180 degrees about y): the one behind is in front now
    kfaces::FrameIn back = frame_in();
    back.cam.rot[1] = 1;
    back.cam.rot[3] = 0;
    p = core.plan(back);
    CHECK(!draw_of(p, front) && draw_of(p, behind));

    // bounds: every corner of every face (corner, +u, +v, +u+v)
    std::vector<KilnRenderFace> f = {face(1, 2, 3)};
    f[0].edge_u[0] = -4;
    f[0].edge_v[1] = 0;
    f[0].edge_v[2] = 2;
    const kfaces::Bounds bb = kfaces::bounds_of(f.data(), 1);
    CHECK(bb.any && bb.lo[0] == -3 && bb.hi[0] == 1 && bb.lo[1] == 2 && bb.hi[1] == 2 && bb.lo[2] == 3 && bb.hi[2] == 5);
    CHECK(!kfaces::bounds_of(nullptr, 0).any);
    // the box test itself: in the camera's view volume, or not
    const krender::Camera cam = frame_in().cam;
    const float lo[3] = {-1, -1, 9}, hi[3] = {1, 1, 11};
    const double zero[3] = {0, 0, 0};
    CHECK(kfaces::box_in_view(cam, 16.0 / 9.0, zero, lo, hi));
    const double left[3] = {-100, 0, 0};
    CHECK(!kfaces::box_in_view(cam, 16.0 / 9.0, left, lo, hi));
    const double up[3] = {0, 30, 0};  // above the 30 degree half angle at 10 m (tan 30 * 11 = 6.4)
    CHECK(!kfaces::box_in_view(cam, 16.0 / 9.0, up, lo, hi));
}

static void math() {
    // back faces: the front is where cross(u, v) points; a camera at the origin sees the square at z = 10 from -z
    const float u[3] = {1, 0, 0}, v[3] = {0, 1, 0};
    const float at[3] = {0, 0, 10};  // the face's corner relative to the camera
    CHECK(!kfaces::front_facing(at, u, v));  // cross = +z, pointing away from the camera
    CHECK(kfaces::front_facing(at, v, u));   // swapped edges: facing the camera
    const float beside[3] = {0, 0, -10};
    CHECK(kfaces::front_facing(beside, u, v));

    // the clip position the vertex shader makes equals render_math's projection
    const krender::Camera cam{{10, 2, -5}, {0, 0.38268343f, 0, 0.92387953f}, krender::fov_radians(60.0f), 0.1f};  // 45 deg about y
    const double origin[3] = {14, 3, 1};
    const kfaces::View view = kfaces::view_of(cam, 1920, 1080, origin);
    const float corner[3] = {0.5f, -1.0f, 2.0f};
    float clip[4];
    kfaces::to_clip(view, corner, clip);
    const double world[3] = {origin[0] + corner[0], origin[1] + corner[1], origin[2] + corner[2]};
    float px[3];
    CHECK(krender::project(cam, world, 1920, 1080, px));
    CHECK(clip[3] > 0);
    const float sx = (clip[0] / clip[3] * 0.5f + 0.5f) * 1920, sy = (clip[1] / clip[3] * 0.5f + 0.5f) * 1080;
    CHECK(std::fabs(sx - px[0]) < 0.05f && std::fabs(sy - px[1]) < 0.05f);
    CHECK(std::fabs(clip[3] - px[2]) < 1e-3f);           // w = the camera-space distance (the face's view depth)
    CHECK(std::fabs(clip[2] - (px[2] - 0.1f)) < 1e-3f);  // z = distance - near: clipped at the near plane only

    // reverse-Z depth to metres: 1 at the near plane, 0 for the sky; the planes may come in either order
    CHECK(std::fabs(kfaces::linear_depth(1.0f, 0.01f, 10000.0f) - 0.01f) < 1e-6f);
    CHECK(std::fabs(kfaces::linear_depth(1.0f, 10000.0f, 0.01f) - 0.01f) < 1e-6f);
    CHECK(std::isinf(kfaces::linear_depth(0.0f, 0.01f, 10000.0f)));
    // a point 25 m away, encoded as the game does (reverse Z, finite far), comes back as 25 m
    const float n = 0.01f, f = 10000.0f, z = 25.0f;
    const float d = (n * f / z - n) / (f - n);
    CHECK(std::fabs(kfaces::linear_depth(d, n, f) - z) < 0.01f);
    // covered: a face behind the scene by more than the bias; the relative part grows with distance
    CHECK(kfaces::covered(26.0f, 25.0f, 0.05f, 0.0f));
    CHECK(!kfaces::covered(25.04f, 25.0f, 0.05f, 0.0f));
    CHECK(!kfaces::covered(25.2f, 25.0f, 0.05f, 0.01f));  // 0.05 + 0.252
    CHECK(!kfaces::covered(1e6f, INFINITY, 0.0f, 0.0f));   // the sky covers nothing
    CHECK(kfaces::face_alpha(0.8f, true, 0.25f) == 0.2f && kfaces::face_alpha(0.8f, false, 0.25f) == 0.8f);

    // the overlay pixel's texel in the depth copy (render size; the picture stretched over the swapchain)
    uint32_t tx = 0, ty = 0;
    kfaces::depth_texel(0.5f, 0.5f, 2560, 1440, 1707, 960, &tx, &ty);
    CHECK(tx == 0 && ty == 0);
    kfaces::depth_texel(2559.5f, 1439.5f, 2560, 1440, 1707, 960, &tx, &ty);
    CHECK(tx == 1706 && ty == 959);
    kfaces::depth_texel(1280.0f, 720.0f, 2560, 1440, 1707, 960, &tx, &ty);
    CHECK(tx == 853 && ty == 480);
}

// Rings on the scene (KILN_RENDER_FACES_RINGS, 0.2.0-dev.33.27): batches with KilnRenderRing records.
static KilnRenderFaceBatch ring_desc(double x = 0, double y = 0, double z = 0) {
    KilnRenderFaceBatch b{};
    b.size = sizeof b;
    b.flags = KILN_RENDER_FACES_RINGS;
    b.origin[0] = x;
    b.origin[1] = y;
    b.origin[2] = z;
    return b;  // depth_mode TESTED, no bias, no occluded alpha
}
static KilnRenderFace ring(float x, float y, float z, float radius, float width = 2, float fill = 0) {
    KilnRenderRing r{};
    r.center[0] = x;
    r.center[1] = y;
    r.center[2] = z;
    r.radius = radius;
    r.width = width;
    r.fill = fill;
    r.rgba = 0x40FF80C0u;
    KilnRenderFace f;
    std::memcpy(&f, &r, sizeof f);
    return f;
}

static void rings() {
    // the vertex input of the faces' pipeline reads a ring's record: centre, (radius, width, fill), (reserved), colour
    CHECK(sizeof(KilnRenderRing) == 40 && offsetof(KilnRenderRing, center) == offsetof(KilnRenderFace, corner) &&
          offsetof(KilnRenderRing, radius) == offsetof(KilnRenderFace, edge_u) && offsetof(KilnRenderRing, width) == 16 &&
          offsetof(KilnRenderRing, fill) == 20 && offsetof(KilnRenderRing, reserved) == offsetof(KilnRenderFace, edge_v) &&
          offsetof(KilnRenderRing, rgba) == offsetof(KilnRenderFace, rgba));

    // options: what means nothing for a ring is refused, not ignored
    kfaces::Options o;
    KilnRenderFaceBatch d = ring_desc(1, 2, 3);
    d.flags |= KILN_RENDER_FACES_HIDDEN;
    d.priority = -4;
    CHECK(kfaces::read_options(&d, &o) == KILN_OK && o.rings() && o.priority == -4 && o.origin[2] == 3);
    const auto refused = [&](auto change) {
        KilnRenderFaceBatch b = ring_desc();
        change(b);
        return kfaces::read_options(&b, &o) == KILN_ERR_INVALID_ARGUMENT;
    };
    CHECK(refused([](auto& b) { b.flags |= KILN_RENDER_FACES_CULL_BACK; }));
    CHECK(refused([](auto& b) { b.depth_mode = KILN_RENDER_DEPTH_TESTED_OR_PLAIN; }));
    CHECK(refused([](auto& b) { b.depth_mode = KILN_RENDER_DEPTH_PLAIN; }));
    CHECK(refused([](auto& b) { b.occluded_alpha = 0.5f; }));
    CHECK(refused([](auto& b) { b.depth_bias = 0.1f; }));
    CHECK(refused([](auto& b) { b.depth_bias_rel = 0.1f; }));

    // records: each value's range
    const auto valid = [](KilnRenderFace f) { return kfaces::valid_rings(&f, 1); };
    CHECK(kfaces::valid_rings(nullptr, 0) && !kfaces::valid_rings(nullptr, 1));
    CHECK(valid(ring(0, 0, 10, 3)) && valid(ring(0, 0, 10, 65536, 256, 1)) && valid(ring(0, 0, 10, 0.01f, 0, 0.5f)));
    CHECK(!valid(ring(NAN, 0, 10, 3)) && !valid(ring(0, 65537, 10, 3)));
    CHECK(!valid(ring(0, 0, 10, 0)) && !valid(ring(0, 0, 10, -1)) && !valid(ring(0, 0, 10, NAN)) && !valid(ring(0, 0, 10, 65537)));
    CHECK(!valid(ring(0, 0, 10, 3, -1)) && !valid(ring(0, 0, 10, 3, 257)) && !valid(ring(0, 0, 10, 3, NAN)));
    CHECK(!valid(ring(0, 0, 10, 3, 2, -0.1f)) && !valid(ring(0, 0, 10, 3, 2, 1.1f)));
    KilnRenderFace odd = ring(0, 0, 10, 3);
    odd.edge_v[1] = 1;  // reserved
    CHECK(!valid(odd));

    // bounds and culling: the ball, not the record read as a face
    const KilnRenderFace two[2] = {ring(1, 2, 3, 2), ring(-5, 0, 0, 1)};
    const kfaces::Bounds bb = kfaces::ring_bounds_of(two, 2);
    CHECK(bb.any && bb.lo[0] == -6 && bb.hi[0] == 3 && bb.lo[1] == -1 && bb.hi[1] == 4 && bb.lo[2] == -1 && bb.hi[2] == 5);
    CHECK(!kfaces::ring_bounds_of(nullptr, 0).any);
    kfaces::Core core;
    const KilnHandle front = make(core, 1, {ring(0, 0, 10, 2)}, drawing(), ring_desc());
    const KilnHandle behind = make(core, 1, {ring(0, 0, -10, 2)}, drawing(), ring_desc());
    const KilnHandle around = make(core, 1, {ring(0, 0, -3, 5)}, drawing(), ring_desc());  // its centre behind the camera, the camera inside the ball
    const KilnHandle face_batch = make(core, 1, faces(3), drawing());
    kfaces::Plan p = core.plan(frame_in());
    CHECK(draw_of(p, front) && draw_of(p, front)->test && draw_of(p, front)->opt.rings() && !draw_of(p, behind) && draw_of(p, around));
    CHECK(draw_of(p, face_batch) && !draw_of(p, face_batch)->opt.rings());
    core.drawn(p, 5);
    CHECK(info_of(core, front).drawn == 1 && info_of(core, front).tested == 1 && !*info_of(core, front).detail);
    CHECK(core.wants_depth());

    // a batch keeps its kind, and set_faces checks the records of that kind
    kfaces::Options as_faces, as_rings;
    d = batch_desc();
    CHECK(kfaces::read_options(&d, &as_faces) == KILN_OK);
    d = ring_desc(7, 0, 0);
    CHECK(kfaces::read_options(&d, &as_rings) == KILN_OK);
    CHECK(core.set_options(front, as_faces) == KILN_ERR_INVALID_ARGUMENT && core.set_options(face_batch, as_rings) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(info_of(core, front).version == 0 && core.find_const(front)->opt.rings() && !core.find_const(face_batch)->opt.rings());
    CHECK(core.set_options(front, as_rings) == KILN_OK && core.find_const(front)->opt.origin[0] == 7);
    const KilnRenderFace square = face(0, 0, 10), round = ring(0, 0, 12, 3);
    CHECK(core.set_faces(front, &square, 1) == KILN_ERR_INVALID_ARGUMENT);  // as a ring: a set value in reserved
    CHECK(core.set_faces(front, &round, 1) == KILN_OK && core.find_const(front)->data->bounds.lo[2] == 9);

    // no scene depth: rings are not drawn and say why; faces that may go untested still draw
    p = core.plan(frame_in(false));
    CHECK(!draw_of(p, front) && draw_of(p, face_batch));
    core.drawn(p, 6);
    KilnRenderFaceInfo i = info_of(core, front);
    CHECK(i.state == KILN_RENDER_FACES_LIVE && i.drawn == 0 && i.why_not == KILN_RENDER_FACES_SHOWN_NO_DEPTH && std::strstr(i.detail, "no scene depth"));
    // ... with the true reason, not always the upscaler
    char why[128];
    kfaces::DepthState ds;
    const auto says = [&](bool objects, const char* skip, const char* want) {
        kfaces::no_depth_why(objects, ds, skip, why);
        core.drawn(p, 6, {}, why);
        return std::strstr(info_of(core, front).detail, want) && !*info_of(core, face_batch).detail;
    };
    CHECK(says(true, "", "sigdb feature"));
    ds.feature = true;
    CHECK(says(true, "the game's anti-aliasing does not upscale", "does not upscale") && says(true, "", "last two frames") && says(false, "x", "Vulkan objects"));
    ds.faulted = true;
    CHECK(says(true, "x", "the depth tap stopped"));
    std::snprintf(ds.why, sizeof ds.why, "a fault in the game's DeclareUse");
    CHECK(says(true, "x", "DeclareUse"));
    kfaces::FrameIn blind = frame_in();
    blind.camera = false;
    core.drawn(core.plan(blind), 6);
    CHECK(info_of(core, front).why_not == KILN_RENDER_FACES_SHOWN_NO_CAMERA && std::strstr(info_of(core, front).detail, "camera"));
    core.drawn(p, 6);
    CHECK(info_of(core, face_batch).drawn == 3 && !*info_of(core, face_batch).detail);
    // no pipeline for rings: the same, and the faces of that frame are drawn
    d = ring_desc();
    CHECK(kfaces::read_options(&d, &as_rings) == KILN_OK && core.set_options(front, as_rings) == KILN_OK);
    p = core.plan(frame_in());
    CHECK(draw_of(p, front) && draw_of(p, face_batch));
    core.drawn(p, 7, {front, around});
    i = info_of(core, front);
    CHECK(i.state == KILN_RENDER_FACES_LIVE && i.drawn == 0 && i.tested == 0 && i.why_not == KILN_RENDER_FACES_SHOWN_GPU && std::strstr(i.detail, "pipeline"));
    CHECK(info_of(core, face_batch).drawn == 3 && info_of(core, face_batch).why_not == KILN_RENDER_FACES_SHOWN_ALL && !*info_of(core, face_batch).detail);
    core.drawn(core.plan(frame_in()), 8);  // and the words go once it draws
    CHECK(info_of(core, front).drawn == 1 && !*info_of(core, front).detail);
    // hidden or empty: said at once, without a frame (none is drawn while no batch wants one), and no old words with it
    core.drawn(core.plan(frame_in(false)), 9);
    CHECK(info_of(core, front).why_not == KILN_RENDER_FACES_SHOWN_NO_DEPTH && *info_of(core, front).detail);
    d = ring_desc();
    d.flags |= KILN_RENDER_FACES_HIDDEN;
    CHECK(kfaces::read_options(&d, &as_rings) == KILN_OK && core.set_options(front, as_rings) == KILN_OK);
    i = info_of(core, front);
    CHECK(i.why_not == KILN_RENDER_FACES_SHOWN_HIDDEN && i.drawn == 0 && !*i.detail && i.state == KILN_RENDER_FACES_LIVE);
    CHECK(core.set_faces(face_batch, nullptr, 0) == KILN_OK && info_of(core, face_batch).why_not == KILN_RENDER_FACES_SHOWN_EMPTY);
    CHECK(core.release(front) == KILN_OK && info_of(core, front).why_not == KILN_RENDER_FACES_SHOWN_ENDED && *info_of(core, front).detail);
}

static void depth_tap() {
    // the layout read from sigdb: every name, sane values; anything missing or odd holds the depth with a reason
    kfaces::TapLayout l;
    l.in_depth = 0x20;
    l.in_render = 0x70;
    l.in_near = 0x94;
    l.in_far = 0x90;
    l.input_kind = 7;
    l.input_use = 0x8490;
    l.flush_mask = 0x7ffffffffull;
    l.chunk_write = 8;
    l.chunk_end = 0x10;
    l.chunk_count = 0x18;
    l.type_at = 2;
    l.cmd_last = 0x2e;
    l.writer = 0x10;
    l.chunk = 0x28;
    l.tex_view = 0x38;
    l.tex_width = 0x10;
    l.tex_height = 0x14;
    l.tex_format = 0x21;
    char why[160];
    CHECK(kfaces::tap_layout_ok(l, why));
    kfaces::TapLayout bad = l;
    bad.cmd_last = kfaces::kTapType;  // the game would run Kiln's command as one of its own
    CHECK(!kfaces::tap_layout_ok(bad, why) && std::strstr(why, "command"));
    bad = l;
    bad.type_at = 9;  // the type must sit in the command's first 8 bytes (Kiln's fields follow)
    CHECK(!kfaces::tap_layout_ok(bad, why));
    bad = l;
    bad.in_far = 0x400;  // past the input struct Kiln reads
    CHECK(!kfaces::tap_layout_ok(bad, why));
    bad = l;
    bad.chunk_write = bad.chunk_end;
    CHECK(!kfaces::tap_layout_ok(bad, why));

    // the command Kiln writes: the game's header (u16 size at 0, type at type_at), Kiln's marker and the frame
    uint8_t cmd[kfaces::kTapBytes];
    kfaces::make_tap(l, 77, 2, cmd);
    CHECK(cmd[0] == kfaces::kTapBytes && cmd[1] == 0 && cmd[2] == kfaces::kTapType);
    kfaces::Tap t{};
    CHECK(kfaces::read_tap(l, cmd, &t) && t.seq == 77 && t.slot == 2);
    cmd[20] ^= 1;  // a stray command of the same type
    CHECK(!kfaces::read_tap(l, cmd, &t));
    kfaces::make_tap(l, 77, 2, cmd);
    cmd[2] = 0xF0;  // the upscaler swap's
    CHECK(!kfaces::read_tap(l, cmd, &t));
    CHECK(kfaces::kTapType != 0xF0);  // never the upscaler swap's command (its executor link takes every valid 0xF0)

    // the upscaler state: 0 = no upscaler pass (anti-aliasing without upscaling): no depth this frame
    CHECK(!kfaces::upscaler_on(0) && kfaces::upscaler_on(1) && kfaces::upscaler_on(3));
    // the planes from the inputs, either order; a frame whose planes or render size are odd is skipped; jitter validated
    kfaces::DepthFrame df;
    CHECK(kfaces::depth_frame(1707, 960, 10000.0f, 0.01f, 2560, 1440, 100, &df) && df.near_plane == 0.01f && df.far_plane == 10000.0f &&
          df.jitter_x == 0.0f && df.jitter_y == 0.0f);
    CHECK(kfaces::depth_frame(1707, 960, 10000.0f, 0.01f, 2560, 1440, 100, &df, -0.25f, 0.125f) &&
          df.jitter_x == -0.25f && df.jitter_y == 0.125f);
    CHECK(kfaces::depth_frame(1707, 960, 10000.0f, 0.01f, 2560, 1440, 100, &df, 0.6f, 0.1f) &&
          df.jitter_x == 0.0f && df.jitter_y == 0.0f);
    CHECK(kfaces::depth_frame(1707, 960, 10000.0f, 0.01f, 2560, 1440, 100, &df, NAN, 0.1f) &&
          df.jitter_x == 0.0f && df.jitter_y == 0.0f);
    CHECK(!kfaces::depth_frame(0, 960, 0.01f, 10000.0f, 2560, 1440, 100, &df));
    CHECK(!kfaces::depth_frame(3000, 960, 0.01f, 10000.0f, 2560, 1440, 100, &df));  // larger than the texture
    CHECK(!kfaces::depth_frame(1707, 960, 0.0f, 10000.0f, 2560, 1440, 100, &df));
    CHECK(!kfaces::depth_frame(1707, 960, 5.0f, 5.0f, 2560, 1440, 100, &df));
    CHECK(!kfaces::depth_frame(1707, 960, 0.01f, 10000.0f, 2560, 1440, 126, &df));  // D32 (the first frame): skipped
}

static void capability_rows() {
    kfaces::Backend b = drawing();
    kfaces::CapRow r = kfaces::capability_row(b);
    CHECK(r.state == KILN_CAP_AVAILABLE && r.reason == KILN_CAP_REASON_NONE);
    b.overlay = 0;
    r = kfaces::capability_row(b);
    CHECK(r.state == KILN_CAP_PENDING && r.reason == KILN_CAP_REASON_SESSION);
    b.overlay = 2;
    r = kfaces::capability_row(b);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_FAULTED);
    b.client = false;
    r = kfaces::capability_row(b);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_WRONG_SIDE);

    // the depth row: the sigdb feature, then the hooks, then the overlay
    kfaces::Backend d = drawing();
    kfaces::DepthState s;
    s.feature = false;
    r = kfaces::depth_row(d, s);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_SYMBOL_MISSING && std::strstr(r.text, "ui.world_faces.depth"));
    s.feature = true;
    s.layout_ok = false;
    std::snprintf(s.why, sizeof s.why, "the command type is not above the game's");
    r = kfaces::depth_row(d, s);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_SYMBOL_MISSING && std::strstr(r.text, "command type"));
    s.layout_ok = true;
    r = kfaces::depth_row(d, s);  // nothing asked for depth yet: available (installed on the first batch that wants it)
    CHECK(r.state == KILN_CAP_AVAILABLE);
    s.hook_failed = true;
    std::snprintf(s.why, sizeof s.why, "hooking upscale/client.PassRecord failed");
    r = kfaces::depth_row(d, s);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_FAULTED);
    s.hook_failed = false;
    s.faulted = true;
    r = kfaces::depth_row(d, s);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_FAULTED);
    s.faulted = false;
    d.client = false;
    r = kfaces::depth_row(d, s);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_WRONG_SIDE);
}

static float halton_seq(int i, int base) {
    float f = 1.0f, r = 0.0f;
    while (i > 0) {
        f /= static_cast<float>(base);
        r += f * static_cast<float>(i % base);
        i /= base;
    }
    return r;
}
static float encode_revz(float z, float n, float f) {
    if (!std::isfinite(z) || z <= 0.0f) return 0.0f;
    return (n * f / z - n) / (f - n);
}

static void depth_edge_steadiness() {
    // Jitter sanitization & snorm2x16 packing roundtrip
    float jx = 9.0f, jy = 9.0f;
    kfaces::sanitize_jitter(-0.375f, 0.25f, &jx, &jy);
    CHECK(std::fabs(jx - (-0.375f)) < 1e-6f && std::fabs(jy - 0.25f) < 1e-6f);
    kfaces::sanitize_jitter(0.51f, 0.1f, &jx, &jy);
    CHECK(jx == 0.0f && jy == 0.0f);
    kfaces::sanitize_jitter(NAN, 0.1f, &jx, &jy);
    CHECK(jx == 0.0f && jy == 0.0f);
    kfaces::sanitize_jitter(0.1f, INFINITY, &jx, &jy);
    CHECK(jx == 0.0f && jy == 0.0f);
    CHECK(kfaces::pack_jitter(0.0f, 0.0f) == 0u);
    kfaces::unpack_jitter(0u, &jx, &jy);
    CHECK(jx == 0.0f && jy == 0.0f);
    kfaces::unpack_jitter(kfaces::pack_jitter(-0.375f, 0.4375f), &jx, &jy);
    CHECK(std::fabs(jx - (-0.375f)) < 5e-5f && std::fabs(jy - 0.4375f) < 5e-5f);
    CHECK(std::fabs(kfaces::face_alpha_cov(0.8f, 0.0f, 0.25f) - 0.8f) < 1e-6f);
    CHECK(std::fabs(kfaces::face_alpha_cov(0.8f, 1.0f, 0.25f) - 0.2f) < 1e-6f);
    CHECK(std::fabs(kfaces::face_alpha_cov(0.8f, 0.5f, 0.25f) - 0.5f) < 1e-6f);

    const float kNear = 0.05f, kFar = 6000.0f;
    constexpr int kPhases = 16;
    float jxs[kPhases], jys[kPhases];
    for (int i = 0; i < kPhases; ++i) {
        jxs[i] = halton_seq(i + 1, 2) - 0.5f;
        jys[i] = halton_seq(i + 1, 3) - 0.5f;
    }

    // 1. A rotated box (z = 4 m) in front of a picture on a wall (z = 10 m) across 16 Halton jitter phases,
    //    at render scales 0.5, 2/3, and 1.0.
    //    The game's jitter shifts projected screen coordinates by (+jx, +jy) render pixels, so texel (tx, ty)
    //    samples the unjittered scene at (tx + 0.5 - jx, ty + 0.5 - jy).
    const struct { uint32_t sw, sh, rw, rh; } scales[] = {
        {96, 96, 48, 48},   // scale 0.5
        {96, 96, 64, 64},   // scale 2/3
        {64, 64, 64, 64},   // scale 1.0
    };
    const float d_box = encode_revz(4.0f, kNear, kFar);
    const float d_wall = encode_revz(10.0f, kNear, kFar);
    const float cos_a = std::cos(0.45f), sin_a = std::sin(0.45f);
    const auto in_box_norm = [&](float nx, float ny) {
        // rotated square centered at (0.5, 0.5) in normalized screen coordinates
        const float dx = nx - 0.5f, dy = ny - 0.5f;
        const float rx = dx * cos_a + dy * sin_a, ry = -dx * sin_a + dy * cos_a;
        return std::fabs(rx) < 0.22f && std::fabs(ry) < 0.22f;
    };
    for (const auto& sc : scales) {
        std::vector<std::vector<float>> frames(kPhases, std::vector<float>(size_t{sc.rw} * sc.rh));
        for (int p = 0; p < kPhases; ++p) {
            for (uint32_t ty = 0; ty < sc.rh; ++ty) {
                for (uint32_t tx = 0; tx < sc.rw; ++tx) {
                    const float nx = (static_cast<float>(tx) + 0.5f - jxs[p]) / static_cast<float>(sc.rw);
                    const float ny = (static_cast<float>(ty) + 0.5f - jys[p]) / static_cast<float>(sc.rh);
                    frames[p][size_t{ty} * sc.rw + tx] = in_box_norm(nx, ny) ? d_box : d_wall;
                }
            }
        }
        struct Stats { float worst_swing; double mean_diff; bool interior_ok; bool exterior_ok; };
        auto measure = [&](float jsign) {
            float worst_swing = 0.0f;
            double diff_sum = 0.0;
            size_t edge_px = 0;
            bool interior_ok = true, exterior_ok = true;
            for (uint32_t oy = 4; oy + 4 < sc.sh; ++oy) {
                for (uint32_t ox = 4; ox + 4 < sc.sw; ++ox) {
                    const float px = static_cast<float>(ox) + 0.5f;
                    const float py = static_cast<float>(oy) + 0.5f;
                    float vals[kPhases];
                    float lo = 1.0f, hi = 0.0f;
                    for (int p = 0; p < kPhases; ++p) {
                        vals[p] = kfaces::depth_coverage(frames[p].data(), sc.rw, sc.rh, px, py, sc.sw, sc.sh,
                                                         jsign * jxs[p], jsign * jys[p], 1.0f / 9.9f, 0.0f, 0.0f,
                                                         kNear, kFar, 0.02f, 0.001f);
                        lo = std::min(lo, vals[p]);
                        hi = std::max(hi, vals[p]);
                    }
                    const float nx = px / static_cast<float>(sc.sw), ny = py / static_cast<float>(sc.sh);
                    const float dx = nx - 0.5f, dy = ny - 0.5f;
                    const float rx = std::fabs(dx * cos_a + dy * sin_a), ry = std::fabs(-dx * sin_a + dy * cos_a);
                    const float signed_d = (std::max(rx, ry) - 0.22f) * static_cast<float>(sc.rw);  // ~render texels from edge
                    if (signed_d < -3.0f) {
                        for (float v : vals)
                            if (v != 1.0f) interior_ok = false;
                    } else if (signed_d > 3.0f) {
                        for (float v : vals)
                            if (v != 0.0f) exterior_ok = false;
                    } else if (std::fabs(signed_d) <= 2.0f) {
                        worst_swing = std::max(worst_swing, hi - lo);
                        double fd = 0.0;
                        for (int p = 0; p < kPhases; ++p)
                            fd += std::fabs(vals[p] - vals[(p + kPhases - 1) % kPhases]);
                        diff_sum += fd / kPhases;
                        ++edge_px;
                    }
                }
            }
            return Stats{worst_swing, edge_px ? diff_sum / static_cast<double>(edge_px) : 0.0, interior_ok, exterior_ok};
        };
        const Stats pos = measure(+1.0f), zero = measure(0.0f), neg = measure(-1.0f);
        std::printf("edge steadiness %ux%u->%ux%u: +J worst=%.3f mean=%.4f | 0J worst=%.3f mean=%.4f | -J worst=%.3f mean=%.4f\n",
                    sc.sw, sc.sh, sc.rw, sc.rh, pos.worst_swing, pos.mean_diff, zero.worst_swing, zero.mean_diff, neg.worst_swing, neg.mean_diff);
        CHECK(pos.interior_ok && pos.exterior_ok);
        CHECK(pos.worst_swing <= 0.35f);
        CHECK(pos.mean_diff <= 0.055);
        CHECK(pos.mean_diff < zero.mean_diff * 0.65);   // right jitter sign drops mean change well below no-jitter
        CHECK(neg.mean_diff > zero.mean_diff * 1.40);   // wrong jitter sign is strictly worse than no-jitter
    }

    // 2. Picture 2 cm in front of a slanted wall, also at a flat grazing angle (80 deg from normal):
    //    must stay 100% visible (cov == 0.0) across all jitter phases.
    //    Plane in screen space: 1/z(u) = inv_z_center + gx * (u_x - cx) + gy * (u_y - cy).
    {
        const uint32_t sw = 1280, sh = 720, rw = 640, rh = 360;
        const float fov_y = krender::fov_radians(60.0f);
        const float dtheta_per_out_px = 2.0f * std::tan(fov_y * 0.5f) / static_cast<float>(sh);
        for (float slant_deg : {45.0f, 80.0f}) {
            const float z_pic_center = 3.0f;
            const float slope = std::tan(slant_deg * 3.14159265f / 180.0f);
            // 1/z of picture plane at overlay pixel (px, py)
            const float inv_z_c = 1.0f / z_pic_center;
            const float g_out_x = inv_z_c * slope * dtheta_per_out_px;
            const float g_out_y = inv_z_c * 0.25f * slope * dtheta_per_out_px;
            // Wall lies 2 cm behind the picture along the ray (even stricter than 2 cm along normal at 80 deg!)
            const float wall_gap = 0.02f;
            const uint32_t cx = 320, cy = 180;
            // Small 24x24 render patch around (cx, cy), mapped into full 640x360 coords via local 32x32 buffer
            const uint32_t pw = 32, ph = 32, psw = 64, psh = 64;
            std::vector<float> buf(size_t{pw} * ph);
            bool all_visible = true;
            for (int p = 0; p < kPhases; ++p) {
                for (uint32_t ty = 0; ty < ph; ++ty) {
                    for (uint32_t tx = 0; tx < pw; ++tx) {
                        const float ux = static_cast<float>(tx) + 0.5f - jxs[p];
                        const float uy = static_cast<float>(ty) + 0.5f - jys[p];
                        const float ox = ux * 2.0f - 32.0f;
                        const float oy = uy * 2.0f - 32.0f;
                        const float inv_zp = inv_z_c + g_out_x * ox + g_out_y * oy;
                        const float z_wall = 1.0f / inv_zp + wall_gap;
                        buf[size_t{ty} * pw + tx] = encode_revz(z_wall, kNear, kFar);
                    }
                }
                for (uint32_t oy = 12; oy < 52; oy += 5) {
                    for (uint32_t ox = 12; ox < 52; ox += 5) {
                        const float px = static_cast<float>(ox) + 0.5f, py = static_cast<float>(oy) + 0.5f;
                        const float inv_zp = inv_z_c + g_out_x * (px - 32.0f) + g_out_y * (py - 32.0f);
                        const float cov = kfaces::depth_coverage(buf.data(), pw, ph, px, py, psw, psh,
                                                                 jxs[p], jys[p], inv_zp, g_out_x, g_out_y,
                                                                 kNear, kFar, 0.0f, 0.0f);
                        if (cov != 0.0f) all_visible = false;
                    }
                }
            }
            CHECK(all_visible);
            // Also verify the wall IS occluded when the picture is 2 cm BEHIND the slanted wall (zero bias)
            for (uint32_t ty = 0; ty < ph; ++ty) {
                for (uint32_t tx = 0; tx < pw; ++tx) {
                    const float ux = static_cast<float>(tx) + 0.5f - jxs[0];
                    const float uy = static_cast<float>(ty) + 0.5f - jys[0];
                    const float inv_zp = inv_z_c + g_out_x * (ux * 2.0f - 32.0f) + g_out_y * (uy * 2.0f - 32.0f);
                    const float z_wall_front = 1.0f / inv_zp - wall_gap;
                    buf[size_t{ty} * pw + tx] = encode_revz(z_wall_front, kNear, kFar);
                }
            }
            const float cov_behind = kfaces::depth_coverage(buf.data(), pw, ph, 32.5f, 32.5f, psw, psh,
                                                            jxs[0], jys[0], inv_z_c, g_out_x, g_out_y,
                                                            kNear, kFar, 0.0f, 0.0f);
            CHECK(cov_behind == 1.0f);
            (void)sw; (void)rw; (void)rh; (void)cx; (void)cy;
        }
        // At a grazing angle the plane can change by more than a factor of two across a 4x4 footprint.
        for (float factor : {0.95f, 1.05f}) {
            float wall[8 * 8]{};
            for (int i = 0; i < 64; ++i) {
                const float inv = 0.01f + 0.008f * ((i % 8) + 0.125f - 4.25f);
                if (inv > 0) wall[i] = encode_revz(1.0f / (inv * factor), kNear, kFar);
            }
            const float cov = kfaces::depth_coverage(wall, 8, 8, 8.5f, 8.5f, 16, 16, 0.375f, 0.125f,
                                                      0.01f, 0.004f, 0, kNear, kFar, 0, 0);
            CHECK(cov == (factor < 1 ? 0.0f : 1.0f));
        }
        // Clamped extrapolation at degenerate/extreme gradients: never NaN, never negative depth
        std::vector<float> flat(16 * 16, encode_revz(5.0f, kNear, kFar));
        const float c_huge = kfaces::depth_coverage(flat.data(), 16, 16, 8.5f, 8.5f, 16, 16,
                                                    0.0f, 0.0f, 0.1f, 50.0f, -50.0f, kNear, kFar, 0.0f, 0.0f);
        CHECK(std::isfinite(c_huge) && c_huge >= 0.0f && c_huge <= 1.0f);
    }

    // 3. Border clamping (corners of depth copy, no OOB read), sky (0 covers nothing), and invalid/unknown jitter.
    {
        const uint32_t w = 8, h = 8;
        std::vector<float> sky(w * h, 0.0f);
        CHECK(kfaces::depth_coverage(sky.data(), w, h, 0.5f, 0.5f, 16, 16, -0.45f, -0.45f, 0.001f, 0.0f, 0.0f, kNear, kFar, 0.0f, 0.0f) == 0.0f);
        CHECK(kfaces::depth_coverage(sky.data(), w, h, 15.5f, 15.5f, 16, 16, 0.45f, 0.45f, 0.001f, 0.0f, 0.0f, kNear, kFar, 0.0f, 0.0f) == 0.0f);

        std::vector<float> wall(w * h, encode_revz(2.0f, kNear, kFar));
        CHECK(kfaces::depth_coverage(wall.data(), w, h, 0.5f, 0.5f, 16, 16, -0.45f, -0.45f, 0.1f, 0.0f, 0.0f, kNear, kFar, 0.0f, 0.0f) == 1.0f);
        CHECK(kfaces::depth_coverage(wall.data(), w, h, 15.5f, 15.5f, 16, 16, 0.45f, 0.45f, 0.1f, 0.0f, 0.0f, kNear, kFar, 0.0f, 0.0f) == 1.0f);

        // Out-of-range or NaN jitter falls back to J = 0 while keeping the wider smooth filter on
        std::vector<float> split(w * h, encode_revz(10.0f, kNear, kFar));
        for (uint32_t y = 0; y < h; ++y)
            for (uint32_t x = 0; x < 4; ++x) split[y * w + x] = encode_revz(2.0f, kNear, kFar);
        const float c_zero = kfaces::depth_coverage(split.data(), w, h, 8.0f, 8.0f, 16, 16, 0.0f, 0.0f, 0.2f, 0.0f, 0.0f, kNear, kFar, 0.0f, 0.0f);
        const float c_nan = kfaces::depth_coverage(split.data(), w, h, 8.0f, 8.0f, 16, 16, NAN, 0.2f, 0.2f, 0.0f, 0.0f, kNear, kFar, 0.0f, 0.0f);
        const float c_big = kfaces::depth_coverage(split.data(), w, h, 8.0f, 8.0f, 16, 16, 0.9f, 0.0f, 0.2f, 0.0f, 0.0f, kNear, kFar, 0.0f, 0.0f);
        CHECK(c_zero > 0.0f && c_zero < 1.0f);  // smooth filter is active even when J = 0
        CHECK(std::fabs(c_nan - c_zero) < 1e-6f && std::fabs(c_big - c_zero) < 1e-6f);
    }
}

int main() {
    abi_layout();
    arguments();
    limits_and_refusals();
    ends();
    batching_and_budget();
    culling();
    math();
    depth_edge_steadiness();
    rings();
    depth_tap();
    capability_rows();
    std::printf("faces_test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
