// SPDX-License-Identifier: MIT
// kiln.camera's render transaction (S5) without a game: the math on the reference model's vectors
// (out/camera/evidence/test_camera_contract.py), the timeline, and the LOCAL_VISUAL backend on a fake renderer and a
// fake clock with the real lease model: only the 52 pose bytes and xmm6 are written, Applied comes after the frame
// showed it, the limits and refusals, blends, expiry, End, a later writer, a fault, the world and the owner going.
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <string>
#include <vector>

#include "../cam_math.h"
#include "../profile.h"
#include "../render_tx.h"
#include "../shake.h"
#include "../timeline.h"

static int checks;
#define CHECK(x)                                                         \
    do {                                                                 \
        ++checks;                                                        \
        if (!(x)) {                                                      \
            std::fprintf(stderr, "FAIL render:%d: %s\n", __LINE__, #x);  \
            std::exit(1);                                                \
        }                                                                \
    } while (0)

using namespace kcam;

namespace {

bool near(double a, double b, double eps = 1e-9) { return std::fabs(a - b) <= eps; }
bool near(const Vec3& a, const Vec3& b, double eps = 1e-9) { return length(a - b) <= eps; }

// ---- the math -----------------------------------------------------------------------------------------------------------

void test_math() {
    const double h = std::sqrt(0.5);
    const Quat yaw90{0, h, 0, h};  // +90 degrees about world Y
    CHECK(near(rotate(yaw90, {0, 0, 1}), {1, 0, 0}, 1e-12));
    CHECK(near(rotate(yaw90, {1, 0, 0}), {0, 0, -1}, 1e-12));
    // Hamilton: rotate(a*b, v) == rotate(a, rotate(b, v))
    const Quat pitch{std::sin(0.3), 0, 0, std::cos(0.3)}, yaw{0, std::sin(0.4), 0, std::cos(0.4)};
    const Vec3 v{0.3, -1.2, 2.5};
    CHECK(near(rotate(mul(yaw, pitch), v), rotate(yaw, rotate(pitch, v)), 1e-12));
    CHECK(!near(rotate(mul(pitch, yaw), v), rotate(yaw, rotate(pitch, v)), 1e-3));

    // shortest arc: the negated second quaternion is the same rotation, so halfway is the first (reference vector)
    const Quat id{0, 0, 0, 1}, neg{0, 0, 0, -1};
    CHECK(near(std::fabs(slerp(id, neg, 0.5).w), 1, 1e-12));
    CHECK(near(slerp(id, yaw90, 0).w, 1) && near(slerp(id, yaw90, 1).y, h, 1e-12));
    const Quat half = slerp(id, yaw90, 0.5);  // 45 degrees
    CHECK(near(half.y, std::sin(kPi / 8), 1e-12) && near(half.w, std::cos(kPi / 8), 1e-12));
    const Quat close{0, std::sin(0.001), 0, std::cos(0.001)};  // dot > 0.9995: normalized lerp, still unit
    CHECK(near(norm2(slerp(id, close, 0.5)), 1, 1e-12) && near(slerp(id, close, 0.5).y, std::sin(0.0005), 1e-7));

    CHECK(smoothstep(0) == 0 && smoothstep(1) == 1 && smoothstep(0.5) == 0.5 && smoothstep(-3) == 0 && smoothstep(7) == 1);
    CHECK(near(smoothstep(0.25), 0.15625));

    // 32.32 with ties away from zero, checked before the conversion (reference vectors)
    int64_t f = 0;
    CHECK(metres_to_fixed(0.5 / 4294967296.0, &f) && f == 1);
    CHECK(metres_to_fixed(-0.5 / 4294967296.0, &f) && f == -1);
    CHECK(metres_to_fixed(1.5 / 4294967296.0, &f) && f == 2);
    CHECK(metres_to_fixed(-2.5 / 4294967296.0, &f) && f == -3);
    CHECK(metres_to_fixed(10.5, &f) && f == static_cast<int64_t>(10.5 * 4294967296.0));
    CHECK(metres_to_fixed(1000000.0, &f) && !metres_to_fixed(1000000.001, &f) && !metres_to_fixed(-1000000.001, &f));
    CHECK(!metres_to_fixed(INFINITY, &f) && !metres_to_fixed(NAN, &f));
    CHECK(fixed_to_metres(static_cast<int64_t>(-3.25 * 4294967296.0)) == -3.25);

    Quat q{0, 0, 0, 1.004};
    CHECK(engine_unit(&q) && q.w == 1);
    Quat bad{0, 0, 0, 1.1};
    CHECK(!engine_unit(&bad));
    Quat zero{0, 0, 0, 0};
    CHECK(!engine_unit(&zero));
}

// ---- the timeline ---------------------------------------------------------------------------------------------------------

KilnCameraKey key(uint32_t at, double x, double y, double z, Quat q = {}, float fov = 0) {
    KilnCameraKey k{};
    k.at_ms = at;
    k.pose.position[0] = x, k.pose.position[1] = y, k.pose.position[2] = z;
    k.pose.rotation[0] = static_cast<float>(q.x), k.pose.rotation[1] = static_cast<float>(q.y), k.pose.rotation[2] = static_cast<float>(q.z),
    k.pose.rotation[3] = static_cast<float>(q.w);
    k.fov_y_degrees = fov;
    return k;
}

void test_timeline() {
    // reference: keys (0, origin, q, 40) and (1000, (10,0,0), -q, 80); at 500: (5,0,0), |w| = 1, 60 degrees
    const KilnCameraKey two[] = {key(0, 0, 0, 0, {0, 0, 0, 1}, 40), key(1000, 10, 0, 0, {0, 0, 0, -1}, 80)};
    PathPoint p = path_at(two, 2, 500);
    CHECK(near(p.position, {5, 0, 0}) && near(std::fabs(p.rotation.w), 1, 1e-6) && near(p.fov_degrees, 60));
    CHECK(near(path_at(two, 2, -1).position, {0, 0, 0}) && path_at(two, 2, -1).fov_degrees == 40);  // before: the first key
    CHECK(near(path_at(two, 2, 2000).position, {10, 0, 0}) && path_at(two, 2, 2000).fov_degrees == 80);  // after: the last, held
    CHECK(near(path_at(two, 2, 1000).position, {10, 0, 0}));
    // the enclosing segment of many keys, endpoints exact
    std::vector<KilnCameraKey> many;
    for (uint32_t i = 0; i < 256; ++i) many.push_back(key(i * 10, i, 0, -static_cast<double>(i)));
    CHECK(near(path_at(many.data(), 256, 1234).position, {123.4, 0, -123.4}, 1e-9));
    CHECK(near(path_at(many.data(), 256, 2550).position, {255, 0, -255}) && near(path_at(many.data(), 256, 20).position, {2, 0, -2}));
    const double h = std::sqrt(0.5);
    const KilnCameraKey turn[] = {key(0, 0, 0, 0), key(100, 0, 0, 0, {0, h, 0, h})};
    CHECK(near(path_at(turn, 2, 50).rotation.y, std::sin(kPi / 8), 1e-6));
    const KilnCameraKey one[] = {key(0, 1, 2, 3)};
    CHECK(near(path_at(one, 1, 77).position, {1, 2, 3}));

    CHECK(blend_in_weight(0, 100) == 0 && blend_in_weight(50, 100) == 0.5 && blend_in_weight(100, 100) == 1 && blend_in_weight(0, 0) == 1);
    CHECK(blend_out_weight(899, 1000, 100) == 0 && blend_out_weight(950, 1000, 100) == 0.5 && blend_out_weight(1000, 1000, 100) == 1 &&
          blend_out_weight(999, 1000, 0) == 0);
    const View a{{0, 0, 0}, {0, 0, 0, 1}, 1.0}, b{{10, 0, 0}, {0, h, 0, h}, 2.0};
    const View m = mix(a, b, 0.5);
    CHECK(near(m.position, {5, 0, 0}) && near(m.fov, 1.5) && near(m.rotation.y, std::sin(kPi / 8), 1e-12));
}

// ---- the transaction --------------------------------------------------------------------------------------------------------

struct FakeClock : Clock {
    int64_t now = 5'000'000'000;
    int64_t now_ns() const override { return now; }
    void ms(double d) { now += static_cast<int64_t>(d * 1e6); }
};

const std::map<std::string, int64_t> kConstants = {
    {"camera/render.client_world", 464},     {"camera/render.pose_start", 4616872},   {"camera/render.pose_block1", 4616888},
    {"camera/render.pose_block2", 4616904},  {"camera/render.pose_tail", 4616920},    {"camera/render.near", 4616928},
    {"camera/render.far", 4616932},          {"camera/render.selected_fov", 4616936}, {"camera/render.proj_aspect", 4625336},
    {"camera/render.proj_near", 4625340},    {"camera/render.proj_far", 4625344},     {"camera/render.proj_fov", 4625348},
};
constexpr uint64_t kWorld = 0x7ff612340000ull;
constexpr float kNaturalFov = 1.13446f;

struct FakeRenderer : RendererMem {
    std::vector<uint8_t> bytes = std::vector<uint8_t>(0x469400);
    bool fault_writes = false;
    void (*after_write)(void*) = nullptr;
    void* after_write_user = nullptr;
    uint64_t fault_reads_from = UINT64_MAX;  // reads at or past this offset fault (the projection descriptor: the capture only)
    std::vector<std::pair<uint64_t, size_t>> writes;
    uintptr_t base() const { return reinterpret_cast<uintptr_t>(bytes.data()); }
    bool copy_in(uintptr_t a, void* dst, size_t n) override {
        if (a - base() >= fault_reads_from) return false;
        std::memcpy(dst, reinterpret_cast<const void*>(a), n);
        return true;
    }
    bool copy_out(uintptr_t a, const void* src, size_t n) override {
        writes.push_back({a - base(), n});
        if (fault_writes) return false;
        std::memcpy(reinterpret_cast<void*>(a), src, n);
        if (after_write) after_write(after_write_user);
        return true;
    }
};

struct Env : kcam::Env {
    std::vector<std::string> lines;
    bool done_ok = true;
    bool call_done(KilnCameraDone fn, const KilnCameraResult& r, void* user) override { fn(&r, user); return done_ok; }
    bool call_changed(KilnCameraChanged fn, const KilnCameraChange& c, void* user) override { fn(&c, user); return true; }
    void log_line(const std::string& s) { lines.push_back(s); }
    void log(int32_t, const std::string&) override {}
};
Env* g_env = nullptr;

struct Result {
    bool seen = false;
    KilnCameraResult r{};
    std::string text;
};
void KILN_CALL on_done(const KilnCameraResult* r, void* user) {
    auto* out = static_cast<Result*>(user);
    out->seen = true;
    out->r = *r;
    out->text.assign(r->reason.ptr ? r->reason.ptr : "", r->reason.len);
}
void KILN_CALL on_changed(const KilnCameraChange* c, void*) {
    static const char* const kKind[] = {"?", "applied", "updated", "ended"};
    char line[160];
    std::snprintf(line, sizeof line, "%s lease=%llu rev=%llu end=%u code=%u frame=%llu", kKind[c->kind < 4 ? c->kind : 0], static_cast<unsigned long long>(c->lease),
                  static_cast<unsigned long long>(c->revision), c->end_reason, c->reason_code, static_cast<unsigned long long>(c->frame));
    g_env->log_line(line);
}

struct LocalPlayer : LocalWorld {
    uint32_t id = 1;
    uint32_t local_player() override { return id; }
};

struct FakeSource : SampleSource {
    std::map<uint32_t, EnginePose> at;
    bool fault = false;
    Read read(uint32_t entity, EnginePose* out) override {
        if (fault) return Read::Fault;
        auto it = at.find(entity);
        if (it == at.end()) return Read::Absent;
        *out = it->second;
        return Read::Ok;
    }
    void put(uint32_t entity, double x, double y, double z, Quat q = {}) {
        EnginePose p{};
        p.position[0] = static_cast<int64_t>(std::llround(x * kFixedOne)), p.position[1] = static_cast<int64_t>(std::llround(y * kFixedOne)),
        p.position[2] = static_cast<int64_t>(std::llround(z * kFixedOne));
        p.rotation[0] = static_cast<float>(q.x), p.rotation[1] = static_cast<float>(q.y), p.rotation[2] = static_cast<float>(q.z), p.rotation[3] = static_cast<float>(q.w);
        p.scale[0] = p.scale[1] = p.scale[2] = 2;  // a scaled target: never changes a distance
        at[entity] = p;
    }
};

constexpr uint64_t kAllLocal = KILN_CAMERA_CAP_LOCAL_FOV | KILN_CAMERA_CAP_LOCAL_POSE | KILN_CAMERA_CAP_LOCAL_PROFILE | KILN_CAMERA_CAP_LOCAL_SHAKE;

// One client with a renderer, the lease model and the backend.
struct Rig {
    FakeClock clock;
    Env env;
    Core core{&env};
    Frames frames{&clock};
    SampleBoard board;
    FakeSource source;
    Sampler sampler{&source, &board, &clock};
    LocalPlayer world;
    LocalBackend backend{&core, &frames, &board, &clock, &world};
    FakeRenderer mem;
    RenderLayout layout;
    uint64_t step = 100;
    std::vector<uint8_t> sentinel;
    EnginePose stock{};
    float fov_reg = kNaturalFov;
    bool other_writer = false;  // something after kiln.camera moves the pose before the frame is prepared

    explicit Rig(uint64_t serving = KILN_CAMERA_CAP_LOCAL_FOV | KILN_CAMERA_CAP_LOCAL_POSE) {
        g_env = &env;
        std::string why;
        CHECK(RenderLayout::make([](const char* n, int64_t* out) { auto it = kConstants.find(n); return it != kConstants.end() && (*out = it->second, true); }, &layout, &why));
        frames.set_layout(layout);
        frames.set_selection_hooked(true);
        backend.set_serving(serving);
        core.set_backend(KILN_CAMERA_LOCAL_VISUAL, &backend);
        core.set_writes(true);
        KilnHandle h = 0;
        CHECK(core.subscribe(7, &on_changed, nullptr, &h) == KILN_OK);
        for (size_t i = 0; i < mem.bytes.size(); ++i) mem.bytes[i] = static_cast<uint8_t>(i * 131 + 7);  // a sentinel pattern
        std::memcpy(&mem.bytes[layout.client_world], &kWorld, 8);
        set_stock(0, 1.7, 0);
        put_lens();
        source.put(1, 0, 0, 0);
        core.world_started(kClient, 1);
        frames.world_started(1, kWorld);
        sentinel = mem.bytes;
    }
    void set_stock(double x, double y, double z, Quat q = {}) {
        stock = EnginePose{};
        metres_to_fixed(x, &stock.position[0]), metres_to_fixed(y, &stock.position[1]), metres_to_fixed(z, &stock.position[2]);
        stock.rotation[0] = static_cast<float>(q.x), stock.rotation[1] = static_cast<float>(q.y), stock.rotation[2] = static_cast<float>(q.z),
        stock.rotation[3] = static_cast<float>(q.w);
        stock.scale[0] = stock.scale[1] = stock.scale[2] = 1;
    }
    void put_lens() {
        const float lens[4] = {16.f / 9.f, 0.1f, 1000.f, kNaturalFov};
        std::memcpy(&mem.bytes[layout.proj_aspect], lens, sizeof lens);
    }
    // The game's frame: extraction copies the stock pose, the selection hook runs (fov in xmm6), the store, frame
    // preparation copies the lens, the capture hook runs.
    void frame(double advance_ms = 16) {
        clock.ms(advance_ms);
        std::memcpy(&mem.bytes[layout.pose], &stock, kPoseValueBytes);
        fov_reg = kNaturalFov;
        Renderer r(mem, layout, mem.base());
        if (const uint64_t sel = frames.select(r)) backend.on_select(r, sel, &fov_reg);
        std::memcpy(&mem.bytes[layout.sel_fov()], &fov_reg, 4);  // the original movss
        std::memcpy(&mem.bytes[layout.proj_fov()], &fov_reg, 4);  // frame preparation's copy
        if (other_writer) mem.bytes[layout.pose] ^= 1;
        frames.capture(r);
    }
    // Time passes with the client stepping: a Pre, then a frame at once.
    void later(double ms) {
        pre(ms);
        frame(0);
    }
    // The client Pre: the sampler, the backend's step, the core's deliveries.
    bool pre(double advance_ms = 0) {
        clock.ms(advance_ms);
        uint32_t t[kSampleSlots];
        const uint32_t n = backend.targets(t, kSampleSlots - 1);
        sampler.sample(frames.epoch(), ++step, world.local_player(), t, n);
        frames.set_sample_step(step);
        const bool changed = backend.step();
        core.pre(kClient);
        return changed;
    }
    KilnCameraRequest lens(float degrees, uint32_t duration = 10000) {
        KilnCameraRequest q{};
        q.size = sizeof q;
        q.endpoint = KILN_CAMERA_LOCAL_VISUAL;
        q.parts = KILN_CAMERA_LENS;
        q.lens_source = KILN_CAMERA_LENS_CONSTANT;
        q.fov_y_degrees = degrees;
        q.duration_ms = duration;
        q.profile.rotation[3] = 1;
        return q;
    }
    KilnCameraRequest path(const std::vector<KilnCameraKey>& keys, uint32_t duration = 10000) {
        KilnCameraRequest q = lens(0, duration);
        q.parts = KILN_CAMERA_PATH;
        q.lens_source = KILN_CAMERA_LENS_NONE;
        q.fov_y_degrees = 0;
        q.keys = keys.data();
        q.key_count = static_cast<uint32_t>(keys.size());
        return q;
    }
    KilnCameraLease apply(KilnOwner owner, const KilnCameraRequest& q, Result* r) {
        KilnCameraLease lease = 0;
        CHECK(core.apply(owner, &q, &lease, &on_done, r, kOnClient) == KILN_OK);
        return lease;
    }
    EnginePose pose() const {
        EnginePose p{};
        std::memcpy(&p, &mem.bytes[layout.pose], kPoseValueBytes);
        return p;
    }
    Vec3 position() const {
        const EnginePose p = pose();
        return {fixed_to_metres(p.position[0]), fixed_to_metres(p.position[1]), fixed_to_metres(p.position[2])};
    }
    bool pose_is_stock() const { return std::memcmp(&mem.bytes[layout.pose], &stock, kPoseValueBytes) == 0; }
    // every byte but the selected pose's 52 and the two lens copies is as the rig left it
    bool untouched_elsewhere() const {
        for (size_t i = 0; i < mem.bytes.size(); ++i) {
            if (i >= layout.pose && i < layout.pose + kPoseValueBytes) continue;
            if (i >= layout.sel_fov() && i < layout.sel_fov() + 4) continue;
            if (i >= layout.proj_fov() && i < layout.proj_fov() + 4) continue;
            if (mem.bytes[i] != sentinel[i]) return false;
        }
        return true;
    }
};

void test_lens_only() {
    // camera.local_pose off: a lens alone still works, writes only xmm6, needs no sample
    Rig g(KILN_CAMERA_CAP_LOCAL_FOV);
    g.source.at.clear();  // no local player sample at all
    Result r;
    const KilnCameraLease lease = g.apply(30, g.lens(40), &r);
    CHECK(lease);
    g.pre();
    CHECK(!r.seen);
    g.frame();
    CHECK(near(g.fov_reg, radians(40), 1e-6) && g.pose_is_stock());
    CHECK(!r.seen);  // Applied only after the frame showed it, at the next Pre
    g.pre();
    CHECK(r.seen && r.r.ok && r.r.commit_scope == KILN_CAMERA_COMMIT_CLIENT_FRAME && r.r.revision == 1 && r.r.frame == 1 && r.r.player_entity == 1);
    CHECK(g.env.lines.size() == 1 && g.env.lines[0].rfind("applied lease=1 rev=1", 0) == 0);
    for (int i = 0; i < 10; ++i) g.frame();
    CHECK(near(g.fov_reg, radians(40), 1e-6));
    CHECK(g.backend.counters().wrote_pose == 0 && g.mem.writes.empty());
    CHECK(g.untouched_elsewhere());
    // a path with the pose row off is unavailable, not refused
    std::vector<KilnCameraKey> keys = {key(0, 1, 2, 3)};
    KilnCameraLease l2 = 0;
    Result r2;
    KilnCameraRequest p = g.path(keys);
    CHECK(g.core.apply(31, &p, &l2, &on_done, &r2, kOnClient) == KILN_ERR_UNAVAILABLE);
}

void test_path_writes_only_the_pose() {
    Rig g;
    std::vector<KilnCameraKey> keys = {key(0, 0, 10, 0), key(1000, 10, 10, 0)};
    Result r;
    g.apply(30, g.path(keys, 2000), &r);
    g.pre();
    g.frame();  // T0
    CHECK(near(g.position(), {0, 10, 0}));
    g.pre();
    CHECK(r.seen && r.r.ok);
    g.later(500);
    CHECK(near(g.position(), {5, 10, 0}, 1e-9));
    const EnginePose p = g.pose();
    CHECK(p.scale[0] == 1 && p.scale[1] == 1 && p.scale[2] == 1);  // the scale is the game's
    CHECK(g.fov_reg == kNaturalFov);                               // no lens part: the natural field of view
    g.later(600);
    CHECK(near(g.position(), {10, 10, 0}));  // after the last key: held
    for (const auto& w : g.mem.writes) CHECK(w.first == g.layout.pose && w.second == kPoseValueBytes);
    CHECK(g.untouched_elsewhere());
    // expiry at T0 + 2000 ms: nothing written from then on, Ended(Expired) from the Pre
    g.clock.ms(899);
    g.frame(1);
    CHECK(g.pose_is_stock());
    g.pre();
    CHECK(g.env.lines.back().rfind("ended lease=1 rev=1 end=2", 0) == 0);
}

void test_frame_must_confirm() {
    // something after kiln.camera changes the pose before frame preparation: FrameFault, MayHaveApplied, no Applied
    Rig g;
    std::vector<KilnCameraKey> keys = {key(0, 0, 10, 0)};
    Result r;
    g.apply(30, g.path(keys), &r);
    g.pre();
    g.other_writer = true;
    g.frame();
    g.pre();
    CHECK(r.seen && !r.r.ok && r.r.reason_code == KILN_CAMERA_REASON_FRAME_FAULT && (r.r.flags & KILN_CAMERA_MAY_HAVE_APPLIED));
    CHECK(g.env.lines.empty());
    g.other_writer = false;
    g.frame();
    CHECK(g.pose_is_stock());  // the refused attempt writes nothing more

    // an active lease whose frame is changed later: ended SafetyRejected with FRAME_FAULT
    Result r2;
    g.apply(30, g.lens(50), &r2);
    g.pre();
    g.frame();
    g.pre();
    CHECK(r2.r.ok);
    // move the projection's field of view after us
    Renderer rr(g.mem, g.layout, g.mem.base());
    g.clock.ms(16);
    std::memcpy(&g.mem.bytes[g.layout.pose], &g.stock, kPoseValueBytes);
    g.fov_reg = kNaturalFov;
    const uint64_t sel = g.frames.select(rr);
    g.backend.on_select(rr, sel, &g.fov_reg);
    const float other = 0.5f;
    std::memcpy(&g.mem.bytes[g.layout.proj_fov()], &other, 4);
    g.frames.capture(rr);
    g.pre();
    CHECK(g.env.lines.back().find("end=11 code=18") != std::string::npos);
}

void test_no_frame_deadline() {
    Rig g;
    Result r;
    g.apply(30, g.lens(40), &r);
    g.pre(999);
    CHECK(!r.seen);
    g.pre(2);  // over 1 s without a frame
    CHECK(r.seen && !r.r.ok && r.r.reason_code == KILN_CAMERA_REASON_NO_CAMERA_FRAME && !(r.r.flags & KILN_CAMERA_MAY_HAVE_APPLIED));
    // written but never confirmed (the capture hook did not run): MayHaveApplied
    Result r2;
    g.apply(30, g.lens(40), &r2);
    g.pre();
    {
        std::memcpy(&g.mem.bytes[g.layout.pose], &g.stock, kPoseValueBytes);  // the extraction's copy, then the hook
        Renderer rr(g.mem, g.layout, g.mem.base());
        const uint64_t sel = g.frames.select(rr);
        g.backend.on_select(rr, sel, &g.fov_reg);
        CHECK(near(g.fov_reg, radians(40), 1e-6));
    }
    g.pre(1001);
    CHECK(r2.seen && r2.r.reason_code == KILN_CAMERA_REASON_NO_CAMERA_FRAME && (r2.r.flags & KILN_CAMERA_MAY_HAVE_APPLIED));
    // a path reads no sample: without the local player's copy it is drawn all the same
    Result r3;
    g.source.at.clear();
    std::vector<KilnCameraKey> keys = {key(0, 0, 5, 0)};
    g.apply(30, g.path(keys), &r3);
    g.pre();
    g.frame();
    CHECK(near(g.position(), {0, 5, 0}, 1e-9));
    g.pre();
    CHECK(r3.seen && r3.r.ok);
}

void test_updates_and_timeline() {
    Rig g;
    std::vector<KilnCameraKey> keys = {key(0, 0, 10, 0), key(1000, 10, 10, 0)};
    Result r;
    const KilnCameraLease lease = g.apply(30, g.path(keys, 3000), &r);
    g.pre();
    g.frame();
    g.pre();
    g.later(400);
    CHECK(near(g.position(), {4, 10, 0}, 1e-9));
    // Preserve: the new curve at the time already elapsed
    std::vector<KilnCameraKey> keys2 = {key(0, 0, 20, 0), key(1000, 10, 20, 0)};
    KilnCameraRequest q2 = g.path(keys2, 3000);
    Result u;
    CHECK(g.core.update(30, lease, KILN_CAMERA_PRESERVE_TIMELINE, &q2, &on_done, &u, kOnClient) == KILN_OK);
    g.later(100);
    CHECK(near(g.position(), {5, 20, 0}, 1e-9));
    g.pre();
    CHECK(u.seen && u.r.ok && u.r.revision == 2 && g.env.lines.back().rfind("updated lease=1 rev=2", 0) == 0);
    // Restart: T0 again
    Result u2;
    CHECK(g.core.update(30, lease, KILN_CAMERA_RESTART_TIMELINE, &q2, &on_done, &u2, kOnClient) == KILN_OK);
    g.later(100);
    CHECK(near(g.position(), {0, 20, 0}, 1e-9));
    g.pre();
    CHECK(u2.r.ok && u2.r.revision == 3);
    g.later(250);
    CHECK(near(g.position(), {2.5, 20, 0}, 1e-9));
    // Preserve with no time left: ExpiredUpdate, the old revision stays
    std::vector<KilnCameraKey> keys3 = {key(0, 0, 30, 0), key(100, 1, 30, 0)};
    KilnCameraRequest shortq = g.path(keys3, 200);
    Result u3;
    CHECK(g.core.update(30, lease, KILN_CAMERA_PRESERVE_TIMELINE, &shortq, &on_done, &u3, kOnClient) == KILN_OK);
    g.pre();
    CHECK(u3.seen && !u3.r.ok && u3.r.reason_code == KILN_CAMERA_REASON_EXPIRED_UPDATE && g.core.active_revision(lease) == 3);
    // Preserve with less time left than the new blends: InsufficientLifetime, the old revision stays
    KilnCameraRequest blends = g.path(keys3, 600);
    blends.blend_in_ms = 200, blends.blend_out_ms = 200;
    Result u4;
    CHECK(g.core.update(30, lease, KILN_CAMERA_PRESERVE_TIMELINE, &blends, &on_done, &u4, kOnClient) == KILN_OK);
    g.pre();
    CHECK(u4.seen && !u4.r.ok && u4.r.reason_code == KILN_CAMERA_REASON_INSUFFICIENT_LIFETIME && g.core.active_revision(lease) == 3);
    g.frame();
    CHECK(near(g.position(), {2.66, 20, 0}, 1e-9));  // revision 3 goes on
}

void test_blends_and_end() {
    Rig g(KILN_CAMERA_CAP_LOCAL_FOV);
    KilnCameraRequest q = g.lens(40, 1000);
    q.blend_in_ms = 100, q.blend_out_ms = 200;
    Result r;
    const KilnCameraLease lease = g.apply(30, q, &r);
    g.pre();
    g.frame();  // commit frame: from the natural lens
    CHECK(near(g.fov_reg, kNaturalFov, 1e-6));
    g.pre();
    CHECK(r.r.ok);
    g.frame(50);  // halfway through the blend in (smoothstep 0.5)
    CHECK(near(g.fov_reg, (kNaturalFov + radians(40)) / 2, 1e-6));
    g.frame(50);
    CHECK(near(g.fov_reg, radians(40), 1e-6));
    g.frame(800);  // 900 ms: in the blend out, 0.5 of the way back (smoothstep(0.5))
    CHECK(near(g.fov_reg, (kNaturalFov + radians(40)) / 2, 1e-6));
    // End with a blend out: from the last shown lens to the natural one over 200 ms; done only after it
    Result e;
    CHECK(g.core.end(30, lease, &on_done, &e, kOnClient) == KILN_OK);
    g.pre();
    CHECK(!e.seen);
    const float last = g.fov_reg;
    g.frame(1);  // the release starts here
    CHECK(near(g.fov_reg, last, 1e-6));
    g.frame(100);
    CHECK(near(g.fov_reg, (last + kNaturalFov) / 2, 1e-6));
    g.frame(100);
    CHECK(g.fov_reg == kNaturalFov);
    g.pre();
    CHECK(e.seen && e.r.ok && g.env.lines.back().rfind("ended lease=1 rev=1 end=1", 0) == 0);

    // End without a blend out: at once
    Result r2, e2;
    const KilnCameraLease l2 = g.apply(30, g.lens(60), &r2);
    g.pre();
    g.frame();
    g.pre();
    CHECK(g.core.end(30, l2, &on_done, &e2, kOnClient) == KILN_OK);
    g.frame();
    CHECK(g.fov_reg == kNaturalFov);
    g.pre();
    CHECK(e2.seen && e2.r.ok);
}

void test_supersession() {
    Rig g;
    std::vector<KilnCameraKey> keys = {key(0, 0, 10, 0)};
    Result a, b;
    const KilnCameraLease la = g.apply(30, g.path(keys), &a);
    g.pre();
    g.frame();
    g.pre();
    CHECK(a.r.ok);
    // another owner, a higher priority, a lens with a blend in: shown from its first frame, from the path's view
    KilnCameraRequest q = g.lens(40);
    q.priority = 5;
    q.blend_in_ms = 100;
    const KilnCameraLease lb = g.apply(40, q, &b);
    g.pre();
    g.frame();
    CHECK(g.pose_is_stock() && near(g.fov_reg, kNaturalFov, 1e-6));  // the path's part is gone at once; the lens blends from the shown one
    g.pre();
    CHECK(b.r.ok && b.r.lease == lb);
    const size_t n = g.env.lines.size();
    CHECK(n >= 2 && g.env.lines[n - 2].rfind("ended lease=" + std::to_string(la) + " rev=1 end=6", 0) == 0 &&
          g.env.lines[n - 1].rfind("applied lease=" + std::to_string(lb), 0) == 0);
    // an equal priority is refused Busy and leaves it alone
    Result c;
    KilnCameraRequest q3 = g.lens(30);
    q3.priority = 5;
    g.apply(50, q3, &c);
    g.pre();
    CHECK(c.seen && c.r.reason_code == KILN_CAMERA_REASON_BUSY);
}

void test_limits_and_safety() {
    Rig g(kAllLocal);
    // no distance bound from the player: keys 300 m up and 5 km away are shown where they were authored
    g.pre();
    std::vector<KilnCameraKey> far_keys = {key(0, 0, 300, 0), key(100, 5000, 300, 0)};
    Result r;
    const KilnCameraLease far = g.apply(30, g.path(far_keys), &r);
    g.pre();
    g.frame(0);
    CHECK(near(g.position(), {0, 300, 0}, 1e-6));
    g.pre();
    CHECK(r.seen && r.r.ok);
    g.later(200);  // after the last key it holds that key
    CHECK(near(g.position(), {5000, 300, 0}, 1e-6));
    // the player walks a kilometre away: a path does not depend on where the player is
    g.source.put(1, -1000, 0, 0);
    g.later(16);
    CHECK(near(g.position(), {5000, 300, 0}, 1e-6));
    // no client Pre for over 250 ms (a hitch while the renderer draws on): a path needs no player sample, it goes on
    g.frame(300);
    g.frame(300);
    CHECK(near(g.position(), {5000, 300, 0}, 1e-6));
    g.pre();
    CHECK(g.core.live_leases() == 1 && g.env.lines.back().find("ended") == std::string::npos);
    Result e;
    CHECK(g.core.end(30, far, &on_done, &e, kOnClient) == KILN_OK);
    g.later(0);
    g.pre();
    CHECK(e.seen && e.r.ok && g.core.live_leases() == 0 && g.pose_is_stock());
    // the world bound stays (the 32.32 conversion, the engine's grids): a shake that would carry a key at the
    // world's edge past +-1,000,000 m is refused Bounds before anything is written
    std::vector<KilnCameraKey> edge = {key(0, 1000000, 1000000, 1000000)};
    KilnCameraRequest q = g.path(edge);
    q.parts |= KILN_CAMERA_SHAKE;
    q.shake = KilnCameraShake{0.5f, 1.0f, 0, 3};
    CHECK(shake_offset(q.shake, 0, q.duration_ms).x > 0 || shake_offset(q.shake, 0, q.duration_ms).y > 0 || shake_offset(q.shake, 0, q.duration_ms).z > 0);
    Result rb;
    g.apply(30, q, &rb);
    g.pre();
    g.frame(0);
    CHECK(g.pose_is_stock());
    g.pre();
    CHECK(rb.seen && !rb.r.ok && rb.r.reason_code == KILN_CAMERA_REASON_BOUNDS);
    // a lens lease goes on without a Pre too
    Result r4;
    g.apply(30, g.lens(40), &r4);
    g.pre();
    g.frame();
    g.pre();
    CHECK(r4.r.ok);
    g.frame(300);
    g.frame(300);
    CHECK(near(g.fov_reg, radians(40), 1e-6));
    // the game's own view is one v1 does not take (a scaled camera): nothing is written
    g.stock.scale[1] = 1.5f;
    g.frame();
    CHECK(g.fov_reg == kNaturalFov && g.pose_is_stock());
    g.stock.scale[1] = 1;
}

void test_world_owner_and_fault() {
    Rig g;
    std::vector<KilnCameraKey> keys = {key(0, 0, 10, 0)};
    Result r;
    g.apply(30, g.path(keys), &r);
    g.pre();
    g.frame();
    g.pre();
    CHECK(r.r.ok);
    // the owner retires: nothing is written from that moment on, before any Pre
    g.core.owner_retiring(30);
    g.frame();
    CHECK(g.pose_is_stock());
    g.pre();
    CHECK(g.backend.plans_held() <= 1);

    // the world stops: nothing of it is written, its lease ends WorldStopped
    Result r2;
    g.apply(31, g.lens(40), &r2);
    g.pre();
    g.frame();
    g.pre();
    CHECK(r2.r.ok);
    g.core.world_stopping(kClient, 1);
    g.frame();
    CHECK(g.fov_reg == kNaturalFov);
    CHECK(g.env.lines.back().find("end=5") != std::string::npos);
    g.core.world_started(kClient, 2);
    g.frames.world_started(2, kWorld);
    g.pre();
    g.frame();
    CHECK(g.fov_reg == kNaturalFov);

    // a write that faults: no visual write for the rest of the world, the rows go off, the lease ends
    Result r3;
    g.apply(32, g.path(keys), &r3);
    g.pre();
    g.mem.fault_writes = true;
    g.frame();
    CHECK(g.pre());  // caps changed
    CHECK(r3.seen && !r3.r.ok && r3.r.reason_code == KILN_CAMERA_REASON_FRAME_FAULT && (r3.r.flags & KILN_CAMERA_MAY_HAVE_APPLIED));
    CHECK(g.backend.caps() == 0);
    uint64_t mask = 0;
    g.core.capabilities(KILN_CAMERA_LOCAL_VISUAL, 0, &mask);
    CHECK(mask == 0);
    g.mem.fault_writes = false;
    g.core.world_stopping(kClient, 2);
    g.core.world_started(kClient, 3);
    g.frames.world_started(3, kWorld);
    CHECK(g.pre());  // a new world: the rows come back
    CHECK(g.backend.caps() != 0);
}


// ---- S6: the follow profile, the shake, the sampler -----------------------------------------------------------------------

Quat yaw_q(double a) { return {0, std::sin(a / 2), 0, std::cos(a / 2)}; }
Quat pitch_q(double a) { return {std::sin(a / 2), 0, 0, std::cos(a / 2)}; }

KilnCameraProfile profile_of(uint32_t follow, float distance, uint32_t mode, Quat rotation = {}) {
    KilnCameraProfile p{};
    p.size = sizeof p;
    p.follow_entity = follow;
    p.distance = distance;
    p.rotation_mode = mode;
    p.rotation[0] = static_cast<float>(rotation.x), p.rotation[1] = static_cast<float>(rotation.y), p.rotation[2] = static_cast<float>(rotation.z),
    p.rotation[3] = static_cast<float>(rotation.w);
    return p;
}

void test_profile_geometry() {
    const Quat id{}, yaw90 = yaw_q(kPi / 2);
    // reference: a target at (10,0,0) turned +90 degrees about Y, distance 5, offset (0,0,2) in its axes, 3 m up, the
    // stock orientation identity (free orbit): camera at (12, 3, -5); absolute metres
    KilnCameraProfile pr = profile_of(9, 5, KILN_CAMERA_FREE_ORBIT);
    pr.offset_local[2] = 2;
    pr.offset_world_y = 3;
    HeadingMemory m;
    Vec3 pos;
    Quat rot;
    CHECK(profile_view(pr, {10, 0, 0}, yaw90, id, &m, &pos, &rot) == ProfileResult::Ok);
    CHECK(near(pos, {12, 3, -5}, 1e-9) && rot.w == 1);
    // free orbit follows the game's orientation: behind the pivot along the stock forward
    CHECK(profile_view(pr, {10, 0, 0}, yaw90, yaw90, &m, &pos, &rot) == ProfileResult::Ok && near(pos, {12 - 5, 3, 0}, 1e-9) && near(rot.y, yaw90.y, 1e-12));

    // the heading drops pitch and roll and keeps the yaw
    Quat h;
    const Quat banked = mul(mul(yaw_q(0.8), pitch_q(0.6)), Quat{0, 0, std::sin(0.2), std::cos(0.2)});
    CHECK(heading_of(banked, &h));
    CHECK(near(rotate(h, {0, 0, 1}).y, 0, 1e-12) && near(rotate(h, {0, 1, 0}).y, 1, 1e-12));
    CHECK(near(h.y, std::sin(0.4), 1e-9) && near(h.w, std::cos(0.4), 1e-9));
    // follow heading with the flyer's 12 degrees down: behind, above the pivot, looking down; pitch of the target ignored
    KilnCameraProfile fh = profile_of(9, 10, KILN_CAMERA_FOLLOW_HEADING, pitch_q(12 * kPi / 180));
    fh.offset_world_y = 4;
    HeadingMemory mh;
    CHECK(profile_view(fh, {0, 0, 0}, mul(yaw90, pitch_q(-1.0)), id, &mh, &pos, &rot) == ProfileResult::Ok);
    const Vec3 fwd = rotate(rot, {0, 0, 1});
    CHECK(fwd.x > 0.97 && near(fwd.y, -std::sin(12 * kPi / 180), 1e-6) && pos.x < 0 && pos.y > 4);  // the rotation crossed the ABI as floats
    CHECK(near(length(pos - Vec3{0, 4, 0}), 10, 1e-9));  // exactly the distance from the pivot
    // straight up: no heading of its own; the last one stays, and a first frame has none
    Vec3 pos2;
    Quat rot2;
    CHECK(profile_view(fh, {0, 0, 0}, pitch_q(-kPi / 2), id, &mh, &pos2, &rot2) == ProfileResult::Ok && near(rot2.y, rot.y, 1e-12));
    HeadingMemory fresh;
    CHECK(profile_view(fh, {0, 0, 0}, pitch_q(-kPi / 2), id, &fresh, &pos2, &rot2) == ProfileResult::NoHeading);
    // fixed world: the rotation as given, the target's turning ignored
    KilnCameraProfile fw = profile_of(9, 2, KILN_CAMERA_FIXED_WORLD, yaw90);
    CHECK(profile_view(fw, {1, 1, 1}, yaw_q(2.5), id, &fresh, &pos2, &rot2) == ProfileResult::Ok && near(pos2, {-1, 1, 1}, 1e-6));
}

void test_shake() {
    KilnCameraShake sh{0.5f, 7.0f, 2000, 123};
    // the reference model's own numbers (shake(.5, 7, 123, t, 10, 2), seconds there)
    const Vec3 a = shake_offset(sh, 1000, 10000);
    CHECK(near(a, {0.013374902915747337, -0.11353465475813093, 0.019346954361648922}, 1e-7));
    const Vec3 b = shake_offset(sh, 9500, 10000);  // in the falloff: a quarter strength
    CHECK(near(b, {-0.003343725728937576, 0.028383663689534877, -0.004836738590411489}, 1e-7));
    KilnCameraShake zero{0.25f, 3.0f, 0, 0};  // seed 0 is 0x9e3779b9
    CHECK(near(shake_offset(zero, 400, 10000), {-0.015021416250746041, 0.0660985061110754, -0.1318466855854053}, 1e-7));
    const ShakePhases p0 = shake_phases(0), pg = shake_phases(0x9e3779b9u);
    CHECK(p0.phi[0] == pg.phi[0] && p0.phi[1] == pg.phi[1] && p0.phi[2] == pg.phi[2]);
    // never above the amplitude, equal for equal seeds, zero at the end
    for (int i = 0; i <= 200; ++i) {
        const Vec3 v = shake_offset(sh, i * 50.0, 10000);
        CHECK(length(v) <= 0.5 + 1e-12);
        const Vec3 w = shake_offset(sh, i * 50.0, 10000);
        CHECK(v.x == w.x && v.y == w.y && v.z == w.z);
    }
    KilnCameraShake other = sh;
    other.seed = 124;
    CHECK(!near(shake_offset(other, 1000, 10000), a, 1e-6));
    CHECK(shake_offset(sh, 10000, 10000).x == 0 && length(shake_offset(sh, 10000, 10000)) == 0);
    CHECK(shake_gain(9000, 10000, 2000) == 0.5 && shake_gain(5000, 10000, 2000) == 1 && shake_gain(9999, 10000, 0) == 1 && shake_gain(10000, 10000, 0) == 0);
}

void test_sampler() {
    FakeClock c;
    SampleBoard board;
    FakeSource src;
    Sampler s(&src, &board, &c);
    src.put(1, 1, 2, 3, yaw_q(0.5));
    src.put(5, -4, 0, 9);
    const uint32_t targets[] = {5, 0, 1, 5, 7, 8};
    s.sample(3, 9, 1, targets, 6);
    SampleSet set;
    CHECK(board.try_read(&set));
    CHECK(set.s[0].entity == 1 && set.s[0].state == kSamplePresent && set.s[0].step == 9 && set.s[0].epoch == 3 && set.s[0].ns == c.now);
    CHECK(near(Vec3{set.s[0].position[0], set.s[0].position[1], set.s[0].position[2]}, {1, 2, 3}) && near(set.s[0].rotation[1], std::sin(0.25), 1e-6));
    // targets once each, never the local player again, 0 skipped; a missing one is "absent"
    CHECK(set.s[1].entity == 5 && set.s[1].state == kSamplePresent && set.s[2].entity == 7 && set.s[2].state == kSampleAbsent && set.s[3].entity == 8);
    CHECK(set.find(0) == &set.s[0] && set.find(5)->position[0] == -4 && set.find(7)->state == kSampleAbsent && !set.find(99));
    // a fault: the sampler stops (nothing usable) until the next world
    src.fault = true;
    s.sample(3, 10, 1, targets, 1);
    CHECK(s.faulted() && board.try_read(&set) && set.s[0].state == kSampleNone);
    src.fault = false;
    s.sample(3, 11, 1, targets, 1);
    CHECK(set.s[0].state == kSampleNone);
    s.world_started();
    s.sample(4, 12, 1, targets, 1);
    CHECK(!s.faulted() && board.try_read(&set) && set.s[0].state == kSamplePresent && set.s[0].epoch == 4);
}

KilnCameraRequest follow_request(Rig& g, const KilnCameraProfile& pr, uint32_t duration = 10000) {
    KilnCameraRequest q = g.lens(0, duration);
    q.parts = KILN_CAMERA_PROFILE;
    q.lens_source = KILN_CAMERA_LENS_NONE;
    q.fov_y_degrees = 0;
    q.profile = pr;
    return q;
}

void test_follow_camera() {
    Rig g(kAllLocal);
    g.source.put(5, 10, 0, 0, yaw_q(kPi / 2));  // its scale is 2: no distance changes with it
    KilnCameraProfile pr = profile_of(5, 4, KILN_CAMERA_FOLLOW_HEADING);
    pr.offset_world_y = 2;
    Result r;
    const KilnCameraLease lease = g.apply(30, follow_request(g, pr), &r);
    uint32_t t[4];
    CHECK(g.backend.targets(t, 3) == 1 && t[0] == 5);  // the sampler copies the target from the next Pre
    g.pre();
    g.frame(0);
    CHECK(near(g.position(), {6, 2, 0}, 1e-6));  // 4 m behind the pivot (10, 2, 0) along the heading +X
    CHECK(near(g.pose().rotation[1], std::sin(kPi / 4), 1e-6));
    g.pre();
    CHECK(r.seen && r.r.ok);
    // one completed step of latency: the frame uses the newest Pre's copy, not where the target is now
    g.source.put(5, 12, 0, 0, yaw_q(kPi / 2));
    g.frame(0);
    CHECK(near(g.position(), {6, 2, 0}, 1e-6));
    g.later(16);
    CHECK(near(g.position(), {8, 2, 0}, 1e-6));
    // the snapshot says which step's samples the frame was built from
    KilnCameraVisual v{};
    v.size = sizeof v;
    CHECK(g.frames.get_visual(&v) == 0 && v.target_sample_step == g.step);
    // the target points straight up: its heading is kept
    g.source.put(5, 12, 0, 0, pitch_q(-kPi / 2));
    g.later(16);
    CHECK(near(g.position(), {8, 2, 0}, 1e-6) && near(g.pose().rotation[1], std::sin(kPi / 4), 1e-6));
    // a Preserve update with the same target and mode keeps the heading; a Restart forgets it
    KilnCameraRequest q2 = follow_request(g, pr);
    Result u;
    CHECK(g.core.update(30, lease, KILN_CAMERA_PRESERVE_TIMELINE, &q2, &on_done, &u, kOnClient) == KILN_OK);
    g.later(16);
    g.pre();
    CHECK(u.seen && u.r.ok && near(g.pose().rotation[1], std::sin(kPi / 4), 1e-6));
    Result u2;
    CHECK(g.core.update(30, lease, KILN_CAMERA_RESTART_TIMELINE, &q2, &on_done, &u2, kOnClient) == KILN_OK);
    g.later(16);
    g.pre(1001);
    CHECK(u2.seen && !u2.r.ok && u2.r.reason_code == KILN_CAMERA_REASON_TARGET_UNAVAILABLE && g.core.active_revision(lease) == 2);
    // the target is gone: TargetLost
    g.source.put(5, 12, 0, 0, yaw_q(kPi / 2));
    g.later(16);
    g.source.at.erase(5);
    g.later(16);
    CHECK(g.pose_is_stock());
    g.pre();
    CHECK(g.env.lines.back().find("end=3 code=10") != std::string::npos);
}

void test_follow_refusals() {
    Rig g(kAllLocal);
    // a target the client world does not have: TargetUnavailable from the Pre that asked for it
    Result r;
    g.apply(30, follow_request(g, profile_of(77, 4, KILN_CAMERA_FIXED_WORLD)), &r);
    g.pre();
    g.pre();
    CHECK(r.seen && !r.r.ok && r.r.reason_code == KILN_CAMERA_REASON_TARGET_UNAVAILABLE);
    // a follow-heading target that points straight up on the first frame: TargetUnavailable
    g.source.put(6, 0, 0, 5, pitch_q(kPi / 2));
    Result r2;
    g.apply(30, follow_request(g, profile_of(6, 4, KILN_CAMERA_FOLLOW_HEADING)), &r2);
    g.pre();
    g.frame(0);
    CHECK(g.pose_is_stock());
    g.pre();
    CHECK(r2.seen && r2.r.reason_code == KILN_CAMERA_REASON_TARGET_UNAVAILABLE);
    // follow 0 is the local player; a stale target sample after it was shown ends the lease SafetyRejected
    g.source.put(1, 0, 0, 0, yaw_q(0));
    Result r3;
    g.apply(30, follow_request(g, profile_of(0, 3, KILN_CAMERA_FOLLOW_HEADING)), &r3);
    g.pre();
    g.frame(0);
    CHECK(near(g.position(), {0, 0, -3}, 1e-9));
    g.pre();
    CHECK(r3.r.ok);
    g.frame(251);
    CHECK(g.pose_is_stock());
    g.pre();
    CHECK(g.env.lines.back().find("end=11") != std::string::npos);
}

// No distance bound from the player for a follow camera either: it needs its target's fresh copy and nothing of the
// player's. Only the world bound stays: +-1,000,000 m on each axis (the 32.32 conversion, the engine's grids).
void test_far_follow_and_world_bound() {
    Rig g(kAllLocal);
    // a target 2 km from the player, and the player not even there to copy: the camera follows the target
    g.source.at.erase(1);
    g.source.put(5, 2000, 0, 0, yaw_q(0));
    Result r;
    const KilnCameraLease lease = g.apply(30, follow_request(g, profile_of(5, 4, KILN_CAMERA_FIXED_WORLD)), &r);
    g.pre();
    g.frame(0);
    CHECK(near(g.position(), {2000, 0, -4}, 1e-6));
    g.pre();
    CHECK(r.seen && r.r.ok);
    // the target goes on to the world's edge: the camera 4 m behind it would be past -1,000,000 m: SafetyRejected
    // (Bounds), nothing written
    g.source.put(5, 2000, 0, -999998, yaw_q(0));
    g.later(16);
    CHECK(g.pose_is_stock());
    g.pre();
    CHECK(g.env.lines.back().rfind("ended lease=" + std::to_string(lease), 0) == 0 && g.env.lines.back().find("end=11 code=21") != std::string::npos);
    // a new request there is refused Bounds before anything is written
    Result r2;
    g.apply(30, follow_request(g, profile_of(5, 4, KILN_CAMERA_FIXED_WORLD)), &r2);
    g.pre();
    g.frame(0);
    CHECK(g.pose_is_stock());
    g.pre();
    CHECK(r2.seen && !r2.r.ok && r2.r.reason_code == KILN_CAMERA_REASON_BOUNDS);
    // 3 m short of the edge it is shown again
    g.source.put(5, 2000, 0, -999993, yaw_q(0));
    Result r3;
    g.apply(30, follow_request(g, profile_of(5, 4, KILN_CAMERA_FIXED_WORLD)), &r3);
    g.pre();
    g.frame(0);
    CHECK(near(g.position(), {2000, 0, -999997}, 1e-6));
    g.pre();
    CHECK(r3.seen && r3.r.ok);

    // a top-down view of a base: straight down from 300 m above a pivot 150 m ahead of the player and 40 m up (past the
    // old 200 m distance and 100 m offsets), with a 2 m shake (past the old 0.5 m) and a 170 degree lens (past 160)
    Rig h(kAllLocal);
    h.source.put(1, 100, 10, 100, yaw_q(0));
    KilnCameraProfile pr = profile_of(0, 300, KILN_CAMERA_FIXED_WORLD, pitch_q(kPi / 2));
    pr.offset_local[2] = 150;
    pr.offset_world_y = 40;
    KilnCameraRequest q = follow_request(h, pr);
    Result r4;
    const KilnCameraLease top = h.apply(30, q, &r4);
    h.pre();
    h.frame(0);
    CHECK(near(h.position(), {100, 350, 250}, 1e-6));
    CHECK(near(rotate(Quat{h.pose().rotation[0], h.pose().rotation[1], h.pose().rotation[2], h.pose().rotation[3]}, {0, 0, 1}), {0, -1, 0}, 1e-6));
    h.pre();
    CHECK(r4.seen && r4.r.ok);
    q.parts |= KILN_CAMERA_SHAKE | KILN_CAMERA_LENS;
    q.shake = KilnCameraShake{2.0f, 45.0f, 0, 7};
    q.lens_source = KILN_CAMERA_LENS_CONSTANT;
    q.fov_y_degrees = 170;
    Result u;
    CHECK(h.core.update(30, top, KILN_CAMERA_PRESERVE_TIMELINE, &q, &on_done, &u, kOnClient) == KILN_OK);
    h.later(16);
    h.pre();
    CHECK(u.seen && u.r.ok);
    const Vec3 d = h.position() - Vec3{100, 350, 250};
    CHECK(length(d) <= 2.0 + 1e-6 && near(h.fov_reg, radians(170), 1e-6));
}

void test_shake_through_the_transaction() {
    // a shake alone moves the game's own pose in the camera's axes, never turns it, and two clients agree
    std::vector<Vec3> seen[2];
    for (int run = 0; run < 2; ++run) {
        Rig g(kAllLocal);
        g.set_stock(3, 2, 1, yaw_q(kPi / 2));
        KilnCameraRequest q = g.lens(0, 1000);
        q.parts = KILN_CAMERA_SHAKE;
        q.lens_source = KILN_CAMERA_LENS_NONE;
        q.fov_y_degrees = 0;
        q.shake = KilnCameraShake{0.5f, 2.0f, 0, 9};
        Result r;
        g.apply(30, q, &r);
        g.pre();
        for (int i = 0; i < 20; ++i) {
            g.later(i ? 37 : 0);
            const Vec3 d = g.position() - Vec3{3, 2, 1};
            CHECK(length(d) <= 0.5 + 1e-6);
            CHECK(near(g.pose().rotation[1], g.stock.rotation[1], 1e-6) && near(g.pose().rotation[3], g.stock.rotation[3], 1e-6) && g.pose().rotation[0] == 0);
            const Vec3 want = rotate(yaw_q(kPi / 2), shake_offset(q.shake, 37.0 * i, 1000));
            CHECK(near(d, want, 1e-6));
            seen[run].push_back(d);
        }
        CHECK(r.r.ok);
    }
    for (size_t i = 0; i < seen[0].size(); ++i) CHECK(seen[0][i].x == seen[1][i].x && seen[0][i].y == seen[1][i].y && seen[0][i].z == seen[1][i].z);
}

// ---- review fixes ---------------------------------------------------------------------------------------------------------

// M1: a drawn staged request that the render path ends before the next Pre (its target's copy stale, its view past the
// world bound, its target gone) is committed (a frame did show it) and ends at once with the right reason; it never
// holds the camera on.
void test_drawn_then_ended_before_pre() {
    for (int variant = 0; variant < 3; ++variant) {
        Rig g(kAllLocal);
        g.source.put(1, 0, 0, 0, yaw_q(0));
        g.source.put(5, 10, 0, 0, yaw_q(kPi / 2));
        // variant 0 follows the local player (follow 0), the others entity 5
        KilnCameraRequest q = follow_request(g, profile_of(variant == 0 ? 0 : 5, 4, KILN_CAMERA_FIXED_WORLD));
        q.blend_out_ms = 500;
        Result r;
        const KilnCameraLease lease = g.apply(30, q, &r);
        g.pre();
        g.frame(0);  // drawn; the capture confirms it
        CHECK(!g.pose_is_stock());
        const uint32_t t[] = {5};
        if (variant == 0) {
            g.frame(300);  // no Pre for 300 ms (a simulation hitch while the renderer draws on): the target's copy is stale
        } else if (variant == 1) {
            g.source.put(5, 10, 0, -999998);  // the target teleports to the world's edge: the camera 4 m behind is past it
            g.sampler.sample(g.frames.epoch(), ++g.step, 1, t, 1);  // the copy reaches the board before the backend's step
            g.frame(0);
        } else {
            g.source.at.erase(5);  // the target goes
            g.sampler.sample(g.frames.epoch(), ++g.step, 1, t, 1);
            g.frame(0);
        }
        CHECK(g.pose_is_stock());
        g.pre();
        CHECK(r.seen && r.r.ok);  // a frame showed it
        CHECK(g.core.live_leases() == 0);
        const size_t n = g.env.lines.size();
        CHECK(n == 2 && g.env.lines[0].rfind("applied lease=" + std::to_string(lease), 0) == 0);
        const char* want = variant == 0 ? "end=11 code=0" : variant == 1 ? "end=11 code=21" : "end=3 code=10";
        CHECK(g.env.lines[1].rfind("ended lease=" + std::to_string(lease), 0) == 0 && g.env.lines[1].find(want) != std::string::npos);
        // End after it: already ended, at once (no blend out to wait for)
        Result e;
        CHECK(g.core.end(30, lease, &on_done, &e, kOnClient) == KILN_OK);
        g.pre();
        CHECK(e.seen && e.r.ok && (e.r.flags & KILN_CAMERA_ALREADY_ENDED));
        // the camera is free for the next request
        Result r2;
        g.apply(31, g.lens(40), &r2);
        g.pre();
        g.frame(0);
        g.pre();
        CHECK(r2.seen && r2.r.ok);
    }
    // End's blend out goes from the last shown view to the game's own: it reads no sample, so it runs to its end on the
    // clock even with no Pre (a path, and a follow camera whose target's copy goes stale during it)
    for (int variant = 0; variant < 2; ++variant) {
        Rig g(kAllLocal);
        std::vector<KilnCameraKey> keys = {key(0, 0, 10, 0)};
        KilnCameraRequest q = variant == 0 ? g.path(keys, 10000) : follow_request(g, profile_of(0, 4, KILN_CAMERA_FIXED_WORLD));
        q.blend_out_ms = 500;
        Result r, e;
        const KilnCameraLease lease = g.apply(30, q, &r);
        g.pre();
        g.frame(0);
        g.pre();
        CHECK(r.r.ok);
        CHECK(g.core.end(30, lease, &on_done, &e, kOnClient) == KILN_OK);
        g.frame(0);
        g.frame(300);
        CHECK(!g.pose_is_stock());  // still blending out
        g.pre();
        CHECK(!e.seen && g.core.live_leases() == 1);
        g.frame(300);
        CHECK(g.pose_is_stock());  // the blend is over: the game's own view
        g.pre();
        CHECK(e.seen && e.r.ok && g.core.live_leases() == 0);
    }
}

void retire_owner_30(void* rig) { static_cast<Rig*>(rig)->core.owner_retiring(30); }
void stop_world_1(void* rig) {
    auto* g = static_cast<Rig*>(rig);
    g->core.world_stopping(kClient, 1);
}

// Should-fix 1: the world and the owner are checked again right before the write (another thread may have ended them
// since the plan was picked).
void test_recheck_before_write() {
    for (int variant = 0; variant < 2; ++variant) {
        Rig g(kAllLocal);
        std::vector<KilnCameraKey> keys = {key(0, 0, 10, 0)};
        KilnCameraRequest q = g.path(keys, 10000);
        q.parts |= KILN_CAMERA_LENS;
        q.lens_source = KILN_CAMERA_LENS_CONSTANT;
        q.fov_y_degrees = 40;
        Result r;
        g.apply(30, q, &r);
        g.pre();
        g.frame(0);
        g.pre();
        CHECK(r.r.ok && !g.pose_is_stock());
        g.backend.set_before_commit_for_test(variant == 0 ? &retire_owner_30 : &stop_world_1, &g);
        g.frame(0);
        CHECK(g.pose_is_stock() && g.fov_reg == kNaturalFov);
        g.backend.set_before_commit_for_test(nullptr, nullptr);
    }
}

// Should-fix 2: a capture that faults leaves nothing that can confirm a write: the write rows go off for the world and
// the live lease ends FrameFault.
void test_capture_fault_turns_writes_off() {
    Rig g(kAllLocal);
    Result r;
    g.apply(30, g.lens(40), &r);
    g.pre();
    g.frame(0);
    g.pre();
    CHECK(r.r.ok && g.backend.caps() == kAllLocal);
    g.mem.fault_reads_from = g.layout.proj_aspect - 4;
    g.frame(0);
    CHECK(g.frames.faulted());
    CHECK(g.pre());  // the rows changed
    CHECK(g.backend.caps() == 0);
    CHECK(g.env.lines.back().find("end=11 code=18") != std::string::npos);
    KilnCameraLease l2 = 0;
    Result r2;
    KilnCameraRequest q = g.lens(50);
    CHECK(g.core.apply(30, &q, &l2, &on_done, &r2, kOnClient) == KILN_ERR_UNAVAILABLE);
    g.mem.fault_reads_from = UINT64_MAX;
    g.core.world_stopping(kClient, 1);
    g.core.world_started(kClient, 2);
    g.frames.world_started(2, kWorld);
    CHECK(g.pre() && g.backend.caps() == kAllLocal);  // the next world starts healthy
}

// Should-fix 4: a capability lost while a lease runs (a row turned off: here the pose row) ends it
// CapabilityLost at once; a lens alone keeps running.
void test_capability_lost() {
    Rig g(kAllLocal);
    std::vector<KilnCameraKey> keys = {key(0, 0, 10, 0)};
    Result r;
    g.apply(30, g.path(keys), &r);
    g.pre();
    g.frame(0);
    g.pre();
    CHECK(r.r.ok);
    g.backend.set_serving(KILN_CAMERA_CAP_LOCAL_FOV);
    g.pre();
    CHECK(g.env.lines.back().find("end=7 code=25") != std::string::npos && g.core.live_leases() == 0);
    // a staged path request when the pose row goes: refused ClientCapability
    g.backend.set_serving(kAllLocal);
    g.pre();
    Result r2;
    g.apply(30, g.path(keys), &r2);
    g.backend.set_serving(KILN_CAMERA_CAP_LOCAL_FOV);
    g.pre();
    CHECK(r2.seen && !r2.r.ok && r2.r.reason_code == KILN_CAMERA_REASON_CLIENT_CAPABILITY);
    // a lens lease is not touched
    Result r3;
    g.apply(30, g.lens(40), &r3);
    g.pre();
    g.frame(0);
    g.pre();
    CHECK(r3.r.ok);
    g.backend.set_serving(KILN_CAMERA_CAP_LOCAL_FOV);
    g.pre();
    g.frame(0);
    CHECK(near(g.fov_reg, radians(40), 1e-6) && g.core.live_leases() == 1);
}

// ---- AimToo: the shown pose goes on to the player's input ---------------------------------------------------------------

// kiln.client's input path as the backend sees it (kiln.internal.client.aim): the pose the next input carries, and its end.
struct FakeAim : AimSink {
    bool bind_ok = true, publish_ok = true;
    bool available() const override { return true; }
    uint64_t confirmed = 0, failed = 0;
    Status status(uint64_t gen) override {
        return failed == gen ? Status::Failed : confirmed == gen ? Status::Confirmed : Status::Pending;
    }
    void input() { confirmed = held; }
    int binds = 0;
    struct Pub {
        uint32_t session = 0;
        uint64_t gen = 0;
        int64_t position[3] = {0, 0, 0};
        float rotation[4] = {0, 0, 0, 0};
        int64_t until = 0;
    };
    std::vector<Pub> pubs;
    std::vector<uint64_t> clears;
    uint64_t held = 0;  // the generation the next input would carry (0: the game's own)
    bool bind(const char** why) override {
        ++binds;
        if (!bind_ok) *why = "no input observation on this build";
        return bind_ok;
    }
    bool publish(uint32_t session, uint64_t gen, const int64_t position[3], const float rotation[4], int64_t until) override {
        if (!publish_ok) return false;
        Pub x;
        x.session = session, x.gen = gen, x.until = until;
        for (int i = 0; i < 3; ++i) x.position[i] = position[i];
        for (int i = 0; i < 4; ++i) x.rotation[i] = rotation[i];
        pubs.push_back(x);
        held = gen;
        return true;
    }
    void clear(uint64_t gen) override {
        clears.push_back(gen);
        if (held == gen) held = 0;
    }
};

constexpr uint64_t kAimRows = KILN_CAMERA_CAP_LOCAL_FOV | KILN_CAMERA_CAP_LOCAL_POSE | KILN_CAMERA_CAP_LOCAL_AIM;
constexpr int64_t kWindowNs = 250'000'000;  // kSnapshotValidNs

KilnCameraRequest aim_too(KilnCameraRequest q) {
    q.input_policy = KILN_CAMERA_AIM_TOO;
    return q;
}

bool carries(const FakeAim::Pub& p, const EnginePose& shown) {
    return std::memcmp(p.position, shown.position, sizeof p.position) == 0 && std::memcmp(p.rotation, shown.rotation, sizeof p.rotation) == 0;
}

void test_aim_pending_input() {
    std::vector<KilnCameraKey> keys = {key(0, 1, 10, 0)};
    int failures = 0;
    for (int scenario = 0; scenario < 4; ++scenario) {
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        Result r;
        g.apply(30, aim_too(g.path(keys, 100)), &r);
        g.pre();
        if (scenario == 1) std::memset(&g.mem.bytes[g.layout.proj_aspect], 0, sizeof(float));
        g.frame();
        const auto first = g.clock.now;
        if (scenario == 2) g.backend.set_serving(KILN_CAMERA_CAP_LOCAL_POSE);
        g.pre();
        bool ok = !r.seen;
        if (scenario == 1) ok = aim.pubs.empty() && !r.r.ok;
        if (scenario == 2) ok = aim.pubs.empty() && r.seen && !r.r.ok;
        if (scenario == 3) ok = aim.pubs.size() == 1 && aim.pubs.front().until <= first + 100'000'000;
        if (!ok) {
            const char* reason[] = {"Ok before any local input write", "invalid snapshot published", "capability lost before handover", "pose outlives lease"};
            std::fprintf(stderr, "FAIL aim: %s\n", reason[scenario]);
            ++failures;
        }
    }
    CHECK(!failures);
}

void test_aim_interrupted_confirmation() {
    int failures = 0;
    for (int test = 0; test < 5; ++test) {
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        std::vector<KilnCameraKey> path = {key(0, 2, 3, 4)};
        Result first, pending, end;
        KilnCameraLease lease = 0;
        const auto request = aim_too(g.path(path));
        if (test >= 3) {
            lease = g.apply(30, g.lens(45, 100), &first);
            g.frame();
            g.pre();
            CHECK(first.r.ok && g.core.update(30, lease, KILN_CAMERA_RESTART_TIMELINE, &request, &on_done, &pending, kOnClient) == KILN_OK);
        } else {
            lease = g.apply(30, request, &pending);
        }
        if (test != 0) {
            g.frame();
            g.pre();
            CHECK(aim.held && !pending.seen);
        }
        if (test == 2) g.core.world_stopping(kClient, 1);
        else if (test == 4) g.pre(100);
        else CHECK(g.core.end(30, lease, &on_done, &end, kOnClient) == KILN_OK);
        g.pre();
        CHECK(pending.seen && !pending.r.ok && !aim.held);
        if (bool(pending.r.flags & KILN_CAMERA_MAY_HAVE_APPLIED) != (test != 0)) {
            const char* reason[] = {"before a frame", "apply End", "world stop", "update End", "holder expiry"};
            std::fprintf(stderr, "FAIL AimToo MayHaveApplied: %s\n", reason[test]);
            ++failures;
        }
    }
    // World stop can race the very first renderer write, before the selection returns.
    for (bool after : {false, true}) {
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        std::vector<KilnCameraKey> path = {key(0, 2, 3, 4)};
        Result pending;
        g.apply(30, aim_too(g.path(path)), &pending);
        if (after) {
            g.mem.after_write = &stop_world_1;
            g.mem.after_write_user = &g;
        } else {
            g.backend.set_before_commit_for_test(&stop_world_1, &g);
        }
        g.frame();
        CHECK(pending.seen && !pending.r.ok && !aim.held);
        CHECK(g.pose_is_stock() == !after);
        CHECK(bool(pending.r.flags & KILN_CAMERA_MAY_HAVE_APPLIED) == after);
    }
    CHECK(!failures);
}

void test_aim_input_receipts() {
    for (bool confirmed : {false, true}) {  // Restart cannot outlive its holder until the new input commits.
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        Result first, update;
        const auto lease = g.apply(30, g.lens(45, 100), &first);
        g.frame();
        const auto expires = g.clock.now + 100'000'000;
        g.pre();
        std::vector<KilnCameraKey> path = {key(0, 2, 3, 4)};
        const auto q = aim_too(g.path(path));
        CHECK(first.r.ok && g.core.update(30, lease, KILN_CAMERA_RESTART_TIMELINE, &q, &on_done, &update, kOnClient) == KILN_OK);
        g.frame();
        g.pre();
        CHECK(aim.held && !update.seen);
        CHECK(aim.pubs.back().until <= expires);  // input runs before the expiry Pre
        if (confirmed) {
            aim.input();
            g.pre();
            CHECK(update.seen && update.r.ok && aim.pubs.back().until == g.clock.now + kWindowNs);
        }
        g.pre(100);
        if (confirmed) CHECK(aim.held && g.core.live_leases() == 1);
        else CHECK(update.seen && !update.r.ok && !aim.held && !g.core.live_leases());
    }
    {   // Even a fresh frame near the end of the confirmation window cannot authorize a late input.
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        std::vector<KilnCameraKey> path = {key(0, 2, 3, 4)};
        Result r;
        const auto deadline = g.clock.now + kFrameDeadlineNs;
        g.apply(30, aim_too(g.path(path)), &r);
        g.frame(950);
        g.pre();
        CHECK(aim.held && !r.seen && aim.pubs.back().until == deadline);
        g.pre(51);
        CHECK(r.seen && !r.r.ok && !aim.held);
    }
    {   // A mount mod ends its follow camera on dismount. No aim remains for the next step.
        FakeAim aim;
        Rig g(kAimRows | KILN_CAMERA_CAP_LOCAL_PROFILE);
        g.backend.set_aim(&aim);
        g.source.put(5, 4, 1, 0);
        Result first, end;
        const auto lease = g.apply(30, aim_too(follow_request(g, profile_of(5, 4, KILN_CAMERA_FOLLOW_HEADING))), &first);
        g.pre();
        g.frame();
        g.pre();
        aim.input();
        g.pre();
        CHECK(first.r.ok && aim.held);
        CHECK(g.core.end(30, lease, &on_done, &end, kOnClient) == KILN_OK && !aim.held);
        g.frame();
        g.pre();
        CHECK(g.pose_is_stock() && end.r.ok);
    }
    std::vector<KilnCameraKey> keys = {key(0, 1, 10, 0), key(1000, 5, 10, 0)};
    for (int test = 0; test < 6; ++test) {
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        Result r;
        const auto lease = g.apply(30, aim_too(g.path(keys)), &r);
        g.pre();
        g.frame();
        g.frame();
        g.pre();
        CHECK(aim.pubs.size() == 1 && carries(aim.pubs.back(), g.pose()) && !r.seen);
        if (test == 0) {
            g.pre(1001);  // no input visit (blocked writer), no false success
            CHECK(r.seen && !r.r.ok && r.r.reason_code == KILN_CAMERA_REASON_CLIENT_CAPABILITY && !aim.held);
        } else if (test == 1) {
            aim.failed = aim.held;
            g.pre();
            CHECK(r.seen && !r.r.ok && (r.r.flags & KILN_CAMERA_MAY_HAVE_APPLIED) && !aim.held);
        } else if (test == 2) {
            g.core.owner_retiring(30);
            CHECK(!aim.held);
            g.pre();
            CHECK(!r.seen && !g.core.live_leases());
        } else if (test == 3) {
            Result end;
            CHECK(g.core.end(30, lease, &on_done, &end, kOnClient) == KILN_OK);
            CHECK(!aim.held);
            g.pre();
            CHECK(r.seen && !r.r.ok && end.r.ok);
        } else if (test == 4) {
            aim.input();
            g.frame();
            g.pre();
            CHECK(r.r.ok && r.r.frame == 2 && aim.pubs.size() == 2);
            aim.failed = aim.held;
            g.pre();
            CHECK(!aim.held && !g.core.live_leases());
        } else {
            g.world.id = 2;
            g.pre();
            CHECK(!aim.held && r.seen && !r.r.ok);
        }
    }
}

void test_aim_too_carries_the_shown_pose() {
    FakeAim aim;
    Rig g(kAimRows);
    std::vector<KilnCameraKey> keys = {key(0, 0, 10, 0, yaw_q(0.5)), key(1000, 10, 10, 0, yaw_q(1.0))};
    const KilnCameraRequest q = aim_too(g.path(keys, 2000));
    // no input path in this client: camera.local_aim is off and the request is unavailable, not accepted
    CHECK(!(g.backend.caps() & KILN_CAMERA_CAP_LOCAL_AIM));
    KilnCameraLease none = 0;
    Result r0;
    CHECK(g.core.apply(30, &q, &none, &on_done, &r0, kOnClient) == KILN_ERR_UNAVAILABLE && !none);
    g.backend.set_aim(&aim);
    CHECK(g.backend.caps() & KILN_CAMERA_CAP_LOCAL_AIM);
    Result r;
    const KilnCameraLease lease = g.apply(30, q, &r);
    CHECK(lease && aim.binds == 1);  // the input path goes in at admit, before anything is drawn
    g.pre();
    CHECK(aim.pubs.empty() && !r.seen);  // nothing shown: nothing for the input, accepted is not applied
    g.frame();
    CHECK(near(g.position(), {0, 10, 0}));
    CHECK(aim.pubs.empty() && !r.seen);  // the render path never hands the input anything: only the Pre does
    g.pre();
    CHECK(aim.held && !r.seen);
    aim.input();
    g.pre();
    CHECK(aim.pubs.size() == 1 && r.seen && r.r.ok && r.r.commit_scope == KILN_CAMERA_COMMIT_CLIENT_FRAME && r.r.frame == 1);
    CHECK(aim.pubs[0].session == 1 && aim.pubs[0].gen && aim.held == aim.pubs[0].gen);
    CHECK(carries(aim.pubs[0], g.pose()));                     // what the frame showed, bit for bit
    CHECK(aim.pubs[0].until == g.clock.now + kWindowNs);       // the capture's time plus the camera's validity window
    const uint64_t gen = aim.pubs[0].gen;
    // a Pre without a newer frame sends nothing again
    g.pre();
    CHECK(aim.pubs.size() == 1 && aim.clears.empty());
    // each newer frame's pose goes on at the Pre after it
    g.later(500);
    CHECK(near(g.position(), {5, 10, 0}, 1e-9) && aim.pubs.size() == 1);
    g.pre();
    CHECK(aim.pubs.size() == 2 && aim.pubs[1].gen == gen && carries(aim.pubs[1], g.pose()));
    CHECK(near(fixed_to_metres(aim.pubs[1].position[0]), 5, 1e-9));
    // a frame read past the window is not sent: kiln.client lets the last one lapse, the plan keeps its claim
    g.frame(0);
    g.pre(300);
    CHECK(aim.pubs.size() == 2 && aim.clears.empty() && aim.held == gen && g.core.live_leases() == 1);
    g.frame(0);
    g.pre();
    CHECK(aim.pubs.size() == 3);
    CHECK(g.backend.counters().aim_published == 3 && g.backend.counters().aim_cleared == 0);
    // End without a blend out: the next frame and the next input are the game's own, at once
    Result e;
    CHECK(g.core.end(30, lease, &on_done, &e, kOnClient) == KILN_OK);
    CHECK(aim.held == 0 && aim.clears == std::vector<uint64_t>{gen});
    g.frame();
    CHECK(g.pose_is_stock());
    g.pre();
    CHECK(e.seen && e.r.ok && aim.pubs.size() == 3 && aim.clears.size() == 1);
    CHECK(g.backend.counters().aim_cleared == 1);
}

void test_aim_too_refusals() {
    FakeAim aim;
    Rig g(kAimRows);
    g.backend.set_aim(&aim);
    std::vector<KilnCameraKey> keys = {key(0, 0, 10, 0)};
    // the input path cannot go in: refused ClientCapability with kiln.client's words, nothing drawn
    aim.bind_ok = false;
    Result r1;
    g.apply(30, aim_too(g.path(keys)), &r1);
    g.pre();
    CHECK(r1.seen && !r1.r.ok && r1.r.reason_code == KILN_CAMERA_REASON_CLIENT_CAPABILITY && !(r1.r.flags & KILN_CAMERA_MAY_HAVE_APPLIED));
    CHECK(r1.text == "no input observation on this build");
    g.frame();
    CHECK(g.pose_is_stock() && aim.pubs.empty());
    aim.bind_ok = true;
    // shown, but the input path refused the pose: Rejected, MayHaveApplied (a frame showed it), never Applied
    aim.publish_ok = false;
    Result r2;
    g.apply(30, aim_too(g.path(keys)), &r2);
    g.pre();
    g.frame();
    CHECK(near(g.position(), {0, 10, 0}));
    g.pre();
    CHECK(r2.seen && !r2.r.ok && r2.r.reason_code == KILN_CAMERA_REASON_CLIENT_CAPABILITY && (r2.r.flags & KILN_CAMERA_MAY_HAVE_APPLIED));
    CHECK(r2.text == "the player's input did not take the camera that was shown" && g.core.live_leases() == 0);
    g.frame();
    CHECK(g.pose_is_stock() && aim.held == 0);
    aim.publish_ok = true;
    // only frames read past the window: never applied, the frame deadline ends it (a frame showed it)
    Result r3;
    g.apply(30, aim_too(g.path(keys)), &r3);
    g.pre();
    for (int i = 0; i < 4 && !r3.seen; ++i) {
        g.frame(0);
        g.pre(300);
    }
    CHECK(r3.seen && !r3.r.ok && r3.r.reason_code == KILN_CAMERA_REASON_NO_CAMERA_FRAME && (r3.r.flags & KILN_CAMERA_MAY_HAVE_APPLIED));
    CHECK(aim.pubs.empty() && aim.held == 0);
    // one late frame, then a fresh one: applied from the fresh one
    Result r4;
    g.apply(30, aim_too(g.path(keys)), &r4);
    g.pre();
    g.frame(0);
    g.pre(300);
    CHECK(!r4.seen && aim.pubs.empty());
    g.frame(0);
    g.pre();
    aim.input();
    g.pre();
    CHECK(r4.seen && r4.r.ok && r4.r.frame == g.frames.published() && aim.pubs.size() == 1);
    // the input path refuses a later pose: the lease ends CapabilityLost and the input is the game's again
    aim.publish_ok = false;
    g.frame();
    g.pre();
    CHECK(g.env.lines.back().find("end=7 code=25") != std::string::npos && g.core.live_leases() == 0);
    CHECK(aim.clears.size() == 1 && aim.clears[0] == aim.pubs[0].gen);
    aim.publish_ok = true;
    // a lens alone moves no pose: AimToo has nothing to carry, the lease applies as a VisualOnly one would
    Result r5;
    const size_t before = aim.pubs.size();
    g.apply(30, aim_too(g.lens(40)), &r5);
    g.pre();
    g.frame();
    g.pre();
    CHECK(r5.seen && r5.r.ok && near(g.fov_reg, radians(40), 1e-6) && aim.pubs.size() == before);
}

// Every way an AimToo plan stops being drawn gives the input back to the game.
void test_aim_too_teardown() {
    std::vector<KilnCameraKey> keys = {key(0, 0, 10, 0)};
    // drawn and active: one AimToo path lease, applied
    auto start = [&](Rig& g, FakeAim& aim, KilnOwner owner, Result* r, uint32_t duration = 10000) {
        const KilnCameraLease l = g.apply(owner, aim_too(g.path(keys, duration)), r);
        g.pre();
        g.frame();
        g.pre();
        aim.input();
        g.pre();
        CHECK(r->r.ok && aim.held);
        return l;
    };
    for (bool takeover : {false, true}) {
        for (bool shown : {false, true}) {
            // A visual-only revision can already have drawn over aim before the next Pre.
            FakeAim aim;
            Rig g(kAimRows);
            g.backend.set_aim(&aim);
            Result r, pending, end;
            auto lease = start(g, aim, 30, &r);
            auto visual = g.lens(45, 100);
            visual.priority = 100;
            if (takeover) lease = g.apply(31, visual, &pending);
            else CHECK(g.core.update(30, lease, KILN_CAMERA_RESTART_TIMELINE, &visual, &on_done, &pending, kOnClient) == KILN_OK);
            if (shown) g.frame();
            CHECK(g.core.end(takeover ? 31 : 30, lease, &on_done, &end, kOnClient) == KILN_OK);
            g.pre();
            CHECK(pending.seen && pending.r.reason_code == KILN_CAMERA_REASON_CANCELLED);
            CHECK(bool(pending.r.flags & KILN_CAMERA_MAY_HAVE_APPLIED) == shown);
            CHECK(bool(aim.held) == (takeover && !shown));
        }
    }
    {   // expiry
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        Result r;
        start(g, aim, 30, &r, 500);
        const uint64_t gen = aim.held;
        g.later(600);
        g.pre();
        CHECK(g.env.lines.back().find("end=2") != std::string::npos && aim.held == 0 && aim.clears.back() == gen);
    }
    {   // End with a blend out: the input follows the blended pose until Released, then is the game's
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        KilnCameraRequest q = aim_too(g.path(keys));
        q.blend_out_ms = 200;
        Result r, e;
        const KilnCameraLease l = g.apply(30, q, &r);
        g.pre();
        g.frame();
        g.pre();
        aim.input();
        g.pre();
        CHECK(r.r.ok && aim.pubs.size() == 1);
        CHECK(g.core.end(30, l, &on_done, &e, kOnClient) == KILN_OK);
        CHECK(aim.held);  // the blend out is still drawn
        g.pre();
        g.frame(1);
        g.frame(100);
        g.pre();
        CHECK(aim.held && aim.pubs.size() == 2 && carries(aim.pubs.back(), g.pose()));
        g.frame(150);
        CHECK(g.pose_is_stock());
        g.pre();
        CHECK(e.seen && e.r.ok && aim.held == 0 && aim.clears.size() == 1);
    }
    {   // The owner goes. Neither a handed-over pose nor a drawn frame survives until the next input.
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        Result r;
        start(g, aim, 30, &r);
        const size_t sent = aim.pubs.size();
        g.frame();  // drawn and confirmed before the retirement: in the outcome ring, not handed over yet
        CHECK(!g.pose_is_stock());
        g.core.owner_retiring(30);
        CHECK(!aim.held);
        g.frame();
        CHECK(g.pose_is_stock());
        g.pre();
        CHECK(aim.held == 0 && aim.clears.size() == 1 && aim.pubs.size() == sent);  // nothing new was handed over
        // a later mod is another owner and its lease another generation: the old one's end does not touch it
        Result r2;
        start(g, aim, 31, &r2);
        CHECK(aim.held && aim.held != aim.clears[0] && aim.pubs.size() == sent + 1);
    }
    {   // retired while staged: a frame showed it, nothing goes to the input, it is never applied
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        Result r;
        g.apply(30, aim_too(g.path(keys)), &r);
        g.pre();
        g.frame();
        g.core.owner_retiring(30);
        g.pre();
        CHECK(aim.pubs.empty() && aim.held == 0 && g.core.live_leases() == 0 && !(r.seen && r.r.ok));
    }
    {   // superseded by another owner's VisualOnly lens: the input is the game's once the new one applies
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        Result a, b;
        start(g, aim, 30, &a);
        KilnCameraRequest q = g.lens(40);
        q.priority = 5;
        g.apply(40, q, &b);
        g.pre();
        g.frame();
        g.pre();
        CHECK(b.r.ok && aim.held == 0 && aim.clears.size() == 1);
    }
    {   // superseded by another AimToo: the newer generation replaces the pose, no gap
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        Result a, b;
        start(g, aim, 30, &a);
        const uint64_t first = aim.held;
        std::vector<KilnCameraKey> other = {key(0, 3, 4, 5)};
        KilnCameraRequest q = aim_too(g.path(other));
        q.priority = 5;
        g.apply(40, q, &b);
        g.pre();
        g.frame();
        g.pre();
        CHECK(!b.seen && aim.held != first && aim.confirmed == first);
        aim.input();
        g.pre();
        CHECK(b.r.ok && aim.held && aim.held != first && carries(aim.pubs.back(), g.pose()));
        CHECK(near(fixed_to_metres(aim.pubs.back().position[0]), 3, 1e-9));
    }
    {   // an update to VisualOnly gives the input back when it applies; back to AimToo takes it again
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        Result r, u1, u2;
        const KilnCameraLease l = start(g, aim, 30, &r);
        KilnCameraRequest plain = g.path(keys);
        CHECK(g.core.update(30, l, 0, &plain, &on_done, &u1, kOnClient) == KILN_OK);
        g.pre();
        CHECK(aim.held);  // the older revision still holds it until the new one is shown
        g.frame();
        g.pre();
        CHECK(u1.r.ok && aim.held == 0 && aim.clears.size() == 1);
        const KilnCameraRequest again = aim_too(g.path(keys));
        CHECK(g.core.update(30, l, 0, &again, &on_done, &u2, kOnClient) == KILN_OK);
        g.pre();
        g.frame();
        g.pre();
        aim.input();
        g.pre();
        CHECK(u2.r.ok && aim.held && aim.pubs.size() == 2);
    }
    {   // camera.local_aim goes off (kiln.client lost its input path): CapabilityLost
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        Result r;
        start(g, aim, 30, &r);
        g.backend.set_serving(KILN_CAMERA_CAP_LOCAL_FOV | KILN_CAMERA_CAP_LOCAL_POSE);
        g.pre();
        CHECK(g.env.lines.back().find("end=7 code=25") != std::string::npos && aim.held == 0 && aim.clears.size() == 1);
    }
    {   // a write fault ends it: the input goes back with the view
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        Result r;
        start(g, aim, 30, &r);
        g.mem.fault_writes = true;
        g.frame();
        g.pre();
        CHECK(g.env.lines.back().find("end=11 code=18") != std::string::npos && aim.held == 0 && aim.clears.size() == 1);
    }
    {   // A host mod also has server callbacks. A fault there retires its aim before any client Pre.
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        Result r, unknown;
        start(g, aim, 30, &r);
        g.core.world_started(kServer, 1);
        CHECK(g.core.end(30, 999, &on_done, &unknown, kOnServer) == KILN_OK);
        g.env.done_ok = false;
        g.core.pre(kServer);
        CHECK(unknown.seen && !aim.held);
        g.frame();
        CHECK(g.pose_is_stock());
        g.pre();
        CHECK(!g.core.live_leases());
    }
    {   // A new world can start without STOPPING. Its first Pre can already have a fresh request.
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        Result r;
        start(g, aim, 30, &r);
        g.core.world_started(kClient, 2);
        g.frames.world_started(2, kWorld);
        Result fresh;
        start(g, aim, 30, &fresh);
        CHECK(aim.pubs.back().session == 2 && aim.clears.size() == 1);
    }
    {   // the world stops: its plan and its pose are forgotten; the next world starts from the game's input
        FakeAim aim;
        Rig g(kAimRows);
        g.backend.set_aim(&aim);
        Result r;
        start(g, aim, 30, &r);
        g.core.world_stopping(kClient, 1);
        g.core.world_started(kClient, 2);
        g.frames.world_started(2, kWorld);
        g.pre();
        CHECK(aim.held == 0 && aim.clears.size() == 1);
        g.frame();
        g.pre();
        CHECK(aim.pubs.size() == 1);  // nothing of the old world goes to the new one
    }
}

// Should-fix 5: more frames than the outcome ring holds between two Pres: the newest are read, the request is applied.
void test_outcome_ring_overrun() {
    Rig g(KILN_CAMERA_CAP_LOCAL_FOV);
    Result r;
    g.apply(30, g.lens(40), &r);
    g.pre();
    for (int i = 0; i < 40; ++i) g.frame(1);
    g.pre();
    CHECK(r.seen && r.r.ok && r.r.frame > 40 - Frames::kOutcomes && r.r.frame <= 40);
    uint64_t cursor = 0;
    Frames::Outcome o;
    uint64_t last = 0;
    int n = 0;
    while (g.frames.next_outcome(&cursor, &o)) {
        CHECK(o.frame > last && o.matched);  // oldest first, the ones overwritten skipped
        last = o.frame;
        ++n;
    }
    CHECK(n == static_cast<int>(Frames::kOutcomes) && last == 40);
}

// Render-path sample refresh: follow targets moving after local_pre (post-SimStep on ticked == 1 frames and
// Hermite-interpolated ticked == 0 intermediate render frames) are sampled freshly in on_select() with zero 1-frame
// staleness and zero overhead when no follow profile is live.
void test_render_refresh_follow_target() {
    struct RefreshSpy {
        Rig* rig = nullptr;
        uint64_t calls = 0;
        bool last_want_player = false;
        std::vector<uint32_t> last_targets;
        bool stop_world_during = false;
        static bool fn(uint32_t epoch, bool want_player, const uint32_t* targets, uint32_t n_targets, SampleSet* out, void* user) {
            auto* s = static_cast<RefreshSpy*>(user);
            ++s->calls;
            s->last_want_player = want_player;
            s->last_targets.assign(targets, targets + n_targets);
            if (!out || !epoch || s->rig->sampler.faulted(epoch)) return false;
            if (s->rig->frames.epoch() != epoch) return false;
            const uint32_t player = want_player ? s->rig->world.local_player() : 0;
            s->rig->sampler.sample_into(epoch, s->rig->step, player, targets, n_targets, out);
            if (s->stop_world_during) {
                s->stop_world_during = false;
                s->rig->core.world_stopping(kClient, epoch);
            }
            if (s->rig->frames.epoch() != epoch) return false;
            if (s->rig->sampler.faulted(epoch)) s->rig->backend.note_sample_fault(epoch);
            return true;
        }
    };

    Rig g(kAllLocal);
    g.sampler.world_started(1);
    RefreshSpy spy;
    spy.rig = &g;
    g.backend.set_refresh(&RefreshSpy::fn, &spy);
    g.source.put(1, 0, 0, 0);
    g.source.put(5, 10, 0, 0);  // horse

    // Zero overhead when no follow camera is active or staged: stock frames, lens-only, path-only, shake-only.
    g.pre();
    g.frame(4);
    g.frame(4);
    CHECK(spy.calls == 0);
    {
        Result rl;
        const KilnCameraLease ll = g.apply(30, g.lens(50), &rl);
        g.pre();
        g.frame(4);
        g.pre();
        CHECK(rl.seen && rl.r.ok && spy.calls == 0);
        Result el;
        CHECK(g.core.end(30, ll, &on_done, &el, kOnClient) == KILN_OK);
        g.frame(4);
        g.pre();
        CHECK(el.seen && el.r.ok && spy.calls == 0);
    }

    // Active FREE_ORBIT follow camera on horse entity 5 (e.g. BodyFraming.Orbit while riding).
    KilnCameraProfile pr = profile_of(5, 4, KILN_CAMERA_FREE_ORBIT);
    pr.offset_world_y = 2;
    KilnCameraRequest q = follow_request(g, pr);
    q.blend_out_ms = 200;
    Result r;
    const KilnCameraLease lease = g.apply(30, q, &r);
    g.pre();  // pre samples player (slot 0) and horse at x = 10.0 into SampleBoard

    // Same tick (ticked == 1), post-SimStep movement before RenderFovSelected: horse moved to x = 10.25.
    // Must be sampled freshly on the first frame (zero 1-frame staleness), must not sample local player,
    // and must NOT clobber SampleBoard (single-writer for client Pre).
    g.source.put(5, 10.25, 0, 0);
    g.frame(4);
    CHECK(spy.calls == 1 && !spy.last_want_player && spy.last_targets.size() == 1 && spy.last_targets[0] == 5);
    CHECK(near(g.position(), {10.25, 2, -4}, 1e-6));
    {
        SampleSet board_copy{};
        CHECK(g.board.try_read(&board_copy));
        CHECK(board_copy.find(0) != nullptr && board_copy.find(0)->state == kSamplePresent);
        CHECK(board_copy.find(5) != nullptr && near(board_copy.find(5)->position[0], 10.0, 1e-9));
    }
    g.pre();
    CHECK(r.seen && r.r.ok);

    // 4 consecutive intermediate ticked == 0 render frames at 240 FPS (4 ms each) with NO pre() between them:
    // horse RenderTransform glides smoothly via HermiteInterpolation -> camera pivot tracks smoothly every frame.
    const double steps[] = {10.50, 10.75, 11.00, 11.25};
    for (int i = 0; i < 4; ++i) {
        g.source.put(5, steps[i], 0, 0);
        g.frame(4);
        CHECK(spy.calls == static_cast<uint64_t>(2 + i));
        CHECK(!spy.last_want_player && spy.last_targets.size() == 1 && spy.last_targets[0] == 5);
        CHECK(near(g.position(), {steps[i], 2, -4}, 1e-6));
    }

    // The frame found the horse but its pose is unusable. Keep the last completed step's copy (10.25),
    // distinct from both the previous render refresh (11.25) and the broken transform.
    g.source.put(5, 99, 0, 0, {0, 0, 0, 0});
    g.frame(4);
    CHECK(near(g.position(), {10.25, 2, -4}, 1e-6));

    // Staged higher-priority follow camera on a different entity (local player = 0) while horse lease is active:
    // if staged target is out of bounds / absent and falls back to active, BOTH targets are refreshed.
    g.source.put(1, 0, 0, -999998);  // player out of world bound -> staged follow refused, falls back to active horse
    KilnCameraRequest q_staged = follow_request(g, profile_of(0, 4, KILN_CAMERA_FIXED_WORLD));
    q_staged.priority = 10;
    Result rs;
    g.apply(31, q_staged, &rs);
    g.source.put(5, 11.50, 0, 0);
    g.frame(4);
    CHECK(spy.last_want_player && spy.last_targets.size() == 1 && spy.last_targets[0] == 5);
    CHECK(near(g.position(), {11.50, 2, -4}, 1e-6));  // fell back cleanly to active horse with fresh sample
    g.pre();
    CHECK(rs.seen && !rs.r.ok && rs.r.reason_code == KILN_CAMERA_REASON_BOUNDS);

    // During End blend-out (release_ns != 0), no sample is needed -> refresh is not called.
    Result e;
    CHECK(g.core.end(30, lease, &on_done, &e, kOnClient) == KILN_OK);
    const uint64_t before_release = spy.calls;
    g.frame(4);
    g.frame(100);
    g.frame(100);
    CHECK(spy.calls == before_release && g.pose_is_stock());
    g.pre();
    CHECK(e.seen && e.r.ok);

    // Entity despawn on an intermediate ticked == 0 render frame ends lease TargetLost and stops refresh calls.
    g.source.put(5, 12.0, 0, 0);
    Result rd;
    const KilnCameraLease ld = g.apply(30, follow_request(g, pr), &rd);
    g.pre();
    g.frame(4);
    CHECK(near(g.position(), {12.0, 2, -4}, 1e-6));
    g.pre();
    CHECK(rd.seen && rd.r.ok);
    g.source.at.erase(5);  // horse despawns between ticks
    const uint64_t before_despawn = spy.calls;
    g.frame(4);
    CHECK(spy.calls == before_despawn + 1 && g.pose_is_stock());
    g.frame(4);  // already ended TargetLost: refresh is not invoked again before Pre
    CHECK(spy.calls == before_despawn + 1 && g.pose_is_stock());
    g.pre();
    CHECK(g.core.live_leases() == 0 && g.env.lines.back().find("end=3 code=10") != std::string::npos);
    (void)ld;

    // A fallback keeps Pre's timestamp. Seeing the same unusable transform again cannot prolong the lease.
    g.source.put(5, 12, 0, 0);
    Result stale;
    g.apply(30, follow_request(g, pr), &stale);
    g.pre();
    g.frame(4);
    g.pre();
    CHECK(stale.seen && stale.r.ok);
    g.source.put(5, 99, 0, 0, {0, 0, 0, 0});
    g.frame(200);
    CHECK(near(g.position(), {12, 2, -4}, 1e-6));
    g.frame(51);
    CHECK(g.pose_is_stock());
    g.pre();
    CHECK(g.core.live_leases() == 0 && g.env.lines.back().find("end=" + std::to_string(KILN_CAMERA_END_SAFETY_REJECTED)) != std::string::npos);

    // Owner retirement halts render-path refresh immediately before Pre.
    g.source.put(5, 13.0, 0, 0);
    Result rret;
    g.apply(32, follow_request(g, pr), &rret);
    g.pre();
    g.frame(4);
    g.pre();
    CHECK(rret.seen && rret.r.ok);
    g.core.owner_retiring(32);
    const uint64_t before_retire = spy.calls;
    g.frame(4);
    CHECK(spy.calls == before_retire && g.pose_is_stock());
    g.pre();
    CHECK(g.core.live_leases() == 0);

    // Staged follow lease faulting during refresh on Frame 1 must NOT draw on Frame 2 from SampleBoard's Pre sample.
    g.source.put(5, 14.0, 0, 0);
    Result rsf;
    g.apply(30, follow_request(g, pr), &rsf);
    g.pre();  // Pre publishes healthy horse sample to SampleBoard
    g.source.fault = true;
    const uint64_t before_staged_fault = spy.calls;
    g.frame(4);  // Frame 1: refresh faults -> LOCAL_PROFILE off, stock view kept
    CHECK(spy.calls == before_staged_fault + 1 && g.sampler.faulted(1) && g.pose_is_stock());
    CHECK((g.backend.caps() & KILN_CAMERA_CAP_LOCAL_PROFILE) == 0);
    g.frame(4);  // Frame 2 before Pre: SampleBoard still has Pre's copy, must still keep stock view
    CHECK(spy.calls == before_staged_fault + 1 && g.pose_is_stock());
    CHECK(g.pre());  // Pre rejects staged with ClientCapability
    CHECK(rsf.seen && !rsf.r.ok && rsf.r.reason_code == KILN_CAMERA_REASON_CLIENT_CAPABILITY && g.core.live_leases() == 0);

    // Cross-world fault isolation: a late epoch-1 fault arriving after world 2 starts must NOT poison world 2.
    g.source.fault = false;
    g.core.world_stopping(kClient, 1);
    g.sampler.world_started(2);
    g.backend.set_serving(kAllLocal);
    g.core.world_started(kClient, 2);
    g.frames.world_started(2, kWorld);
    {
        g.source.fault = true;
        SampleSet stale{};
        g.sampler.sample_into(1, 1, 1, nullptr, 0, &stale);  // stale epoch 1 read must not mark world 2 faulted
        g.backend.note_sample_fault(1);                      // stale epoch 1 fault must not disable world 2 caps
        CHECK(!g.sampler.faulted() && !g.sampler.faulted(2));
        CHECK((g.backend.caps() & KILN_CAMERA_CAP_LOCAL_PROFILE) != 0);
        g.source.fault = false;
    }

    // Local-player follow (follow_entity == 0): want_player == true, targets empty, smooth across ticked == 0 frames.
    g.source.put(1, 20.0, 0, 0);
    Result rp;
    const KilnCameraLease lp = g.apply(30, follow_request(g, profile_of(0, 3, KILN_CAMERA_FREE_ORBIT)), &rp);
    g.pre();
    g.source.put(1, 20.5, 0, 0);
    g.frame(4);
    CHECK(spy.last_want_player && spy.last_targets.empty());
    CHECK(near(g.position(), {20.5, 0, -3}, 1e-6));
    g.pre();
    CHECK(rp.seen && rp.r.ok);
    g.source.put(1, 21.0, 0, 0);
    g.frame(4);
    CHECK(near(g.position(), {21.0, 0, -3}, 1e-6));

    // Sampler fault during render-path refresh on active lease disables KILN_CAMERA_CAP_LOCAL_PROFILE and leaves stock view.
    g.source.fault = true;
    const uint64_t before_fault = spy.calls;
    g.frame(4);
    CHECK(spy.calls == before_fault + 1 && g.sampler.faulted(2) && g.pose_is_stock());
    CHECK((g.backend.caps() & KILN_CAMERA_CAP_LOCAL_PROFILE) == 0);
    g.backend.note_sample_fault(1);  // late reports cannot clear the current world's fault
    CHECK((g.backend.caps() & KILN_CAMERA_CAP_LOCAL_PROFILE) == 0);
    g.frame(4);  // capability already off: refresh is not invoked again before Pre
    CHECK(spy.calls == before_fault + 1 && g.pose_is_stock());
    CHECK(g.pre());  // caps changed; active follow lease ended CapabilityLost
    CHECK(g.core.live_leases() == 0 && g.env.lines.back().find("end=7 code=25") != std::string::npos);
    (void)lp;

    // World stopping mid-refresh discards the sample and writes stock view; subsequent frames do not invoke refresh.
    g.source.fault = false;
    g.core.world_stopping(kClient, 2);
    g.sampler.world_started(3);
    g.backend.set_serving(kAllLocal);
    g.core.world_started(kClient, 3);
    g.frames.world_started(3, kWorld);
    g.source.put(5, 30.0, 0, 0);
    Result rw;
    g.apply(30, follow_request(g, pr), &rw);
    g.pre();
    g.frame(4);
    g.pre();
    CHECK(rw.seen && rw.r.ok);
    spy.stop_world_during = true;
    const uint64_t before_mid_stop = spy.calls;
    g.frame(4);
    CHECK(spy.calls == before_mid_stop + 1 && g.pose_is_stock());
    g.frame(4);  // epoch == 0: refresh is never called again
    CHECK(spy.calls == before_mid_stop + 1 && g.pose_is_stock());
}

void test_follow_rejoin_blend() {
    Rig g(kAllLocal);
    g.source.put(5, 400, 0, 0);
    auto q = follow_request(g, profile_of(5, 4, KILN_CAMERA_FREE_ORBIT));
    Result first;
    g.apply(30, q, &first);
    g.later(0);
    g.pre();
    CHECK(first.r.ok && near(g.position(), {400, 0, -4}, 1e-6));

    // No stock render between worlds. A new rider reuses the same entity numbers.
    g.core.world_stopping(kClient, 1);
    g.core.world_started(kClient, 2);
    g.frames.world_started(2, kWorld);
    g.sampler.world_started(2);
    g.set_stock(10, 2, 0);
    g.source.put(5, 20, 0, 0);
    g.pre();
    q.blend_in_ms = 100;
    Result second;
    g.apply(30, q, &second);
    g.later(0);
    CHECK(g.pose_is_stock());
    g.pre();
    CHECK(second.r.ok);
    g.frame(50);
    CHECK(near(g.position(), {15, 1, -2}, 1e-6));
    g.frame(50);
    CHECK(near(g.position(), {20, 0, -4}, 1e-6));
}

void test_follow_pre_teardown() {
    Rig g(kAllLocal);
    g.source.put(5, 10, 0, 0);
    auto q = follow_request(g, profile_of(5, 4, KILN_CAMERA_FREE_ORBIT), 500);
    q.blend_out_ms = 100;
    Result first, ended;
    const auto lease = g.apply(30, q, &first);
    g.later(0);
    g.pre();
    CHECK(first.r.ok);
    CHECK(g.core.end(30, lease, &on_done, &ended, kOnClient) == KILN_OK);
    uint32_t targets[kSampleSlots];
    CHECK(g.backend.targets(targets, kSampleSlots - 1) == 0);
    g.later(0);
    g.later(100);
    g.pre();
    CHECK(ended.r.ok && g.pose_is_stock());
    Result second;
    g.apply(30, q, &second);
    g.later(0);
    g.pre();
    CHECK(second.r.ok);
    g.clock.ms(500);
    CHECK(g.backend.targets(targets, kSampleSlots - 1) == 0);
    g.pre();
    CHECK(g.core.live_leases() == 0);
}

void test_expired_staged_follow() {
    Rig g(kAllLocal);
    g.source.put(5, 10, 0, 0);
    auto q = follow_request(g, profile_of(5, 4, KILN_CAMERA_FREE_ORBIT), 500);
    Result first, update;
    const auto lease = g.apply(30, q, &first);
    g.later(0);
    g.pre();
    CHECK(first.r.ok);
    q.profile.follow_entity = 6;
    q.duration_ms = 50;
    CHECK(g.core.update(30, lease, KILN_CAMERA_PRESERVE_TIMELINE, &q, &on_done, &update, kOnClient) == KILN_OK);
    g.clock.ms(50);  // the new duration elapsed before the first render of this revision
    uint32_t targets[kSampleSlots];
    CHECK(g.backend.targets(targets, kSampleSlots - 1) == 1 && targets[0] == 5);
    g.later(0);
    CHECK(update.seen && !update.r.ok && update.r.reason_code == KILN_CAMERA_REASON_EXPIRED_UPDATE);
    CHECK(g.core.active_revision(lease) == 1 && near(g.position(), {10, 0, -4}, 1e-6));
}

// Transitions, turning on ticked == 0 frames, expiry refresh skip, late join, and teardown while blending out.
void test_follow_transitions_late_join_and_teardown() {
    struct RefreshSpy {
        Rig* rig = nullptr;
        uint64_t calls = 0;
        static bool fn(uint32_t epoch, bool want_player, const uint32_t* targets, uint32_t n_targets, SampleSet* out, void* user) {
            auto* s = static_cast<RefreshSpy*>(user);
            ++s->calls;
            if (!out || !epoch || s->rig->sampler.faulted(epoch) || s->rig->frames.epoch() != epoch) return false;
            const uint32_t player = want_player ? s->rig->world.local_player() : 0;
            s->rig->sampler.sample_into(epoch, s->rig->step, player, targets, n_targets, out);
            return s->rig->frames.epoch() == epoch;
        }
    };

    Rig g(kAllLocal);
    g.sampler.world_started(1);
    RefreshSpy spy{&g, 0};
    g.backend.set_refresh(&RefreshSpy::fn, &spy);
    g.source.put(1, 0, 0, 0);

    // 1. Late join: follow applied before target replicates to client world -> rejected TargetUnavailable on Pre.
    KilnCameraProfile pr = profile_of(5, 4, KILN_CAMERA_FOLLOW_HEADING);
    pr.offset_world_y = 2;
    Result r_absent;
    g.apply(30, follow_request(g, pr), &r_absent);
    g.pre();
    CHECK(r_absent.seen && !r_absent.r.ok && r_absent.r.reason_code == KILN_CAMERA_REASON_TARGET_UNAVAILABLE);

    // Target replicates during SimStep after Pre (before RenderFovSelected): follow applied after Pre renders on the
    // very same frame via render-path refresh and commits on the next Pre.
    Result r_late;
    KilnCameraRequest q_mount = follow_request(g, pr, 1000);
    q_mount.blend_in_ms = 100;
    q_mount.blend_out_ms = 200;
    const KilnCameraLease lease = g.apply(30, q_mount, &r_late);
    g.source.put(5, 10, 0, 0, {0, 0, 0, 1});
    g.frame(0);  // commit frame (blend_in weight = 0 -> blends seamlessly from stock)
    CHECK(spy.calls == 1 && near(g.position(), {0, 1.7, 0}, 1e-6));
    g.pre();
    CHECK(r_late.seen && r_late.r.ok);

    // Finish blend-in, then rotate horse +90 deg about +Y on a ticked == 0 frame: FOLLOW_HEADING tracks immediately.
    const double h = std::sqrt(0.5);
    const Quat yaw90{0, h, 0, h};
    g.frame(100);  // blend-in complete at x=10, facing +Z -> camera at (10, 2, -4)
    CHECK(near(g.position(), {10, 2, -4}, 1e-6));
    g.source.put(5, 10, 0, 0, yaw90);
    g.frame(4);  // ticked == 0: facing +X -> camera at (6, 2, 0), rotation = yaw90
    CHECK(near(g.position(), {6, 2, 0}, 1e-6));
    CHECK(near(std::fabs(g.pose().rotation[1] - static_cast<float>(h)), 0, 1e-5) &&
          near(std::fabs(g.pose().rotation[3] - static_cast<float>(h)), 0, 1e-5));

    // 2. Smooth renewal & mode transition: Update(PRESERVE_TIMELINE) switches distance 4 -> 6 with 100 ms blend_in,
    // keeping heading while horse keeps turning; then Update(RESTART_TIMELINE) extends duration cleanly.
    KilnCameraProfile pr_far = pr;
    pr_far.distance = 6;
    KilnCameraRequest q_far = follow_request(g, pr_far, 1000);
    q_far.blend_in_ms = 100;
    q_far.blend_out_ms = 200;
    Result u_preserve;
    CHECK(g.core.update(30, lease, KILN_CAMERA_PRESERVE_TIMELINE, &q_far, &on_done, &u_preserve, kOnClient) == KILN_OK);
    g.frame(4);  // staged rev 2 first frame: blends from last_out_ (6, 2, 0)
    CHECK(near(g.position(), {6, 2, 0}, 1e-6));
    g.pre();
    CHECK(u_preserve.seen && u_preserve.r.ok && u_preserve.r.revision == 2);
    g.frame(50);  // halfway through 100 ms blend-in from (6, 2, 0) to (4, 2, 0) -> (5, 2, 0)
    CHECK(near(g.position(), {5, 2, 0}, 1e-5));
    g.frame(50);  // blend-in complete at (4, 2, 0)
    CHECK(near(g.position(), {4, 2, 0}, 1e-6));

    // Switch target horse 5 -> horse 6 with FREE_ORBIT via RESTART_TIMELINE renewal (preserving player orbit through turns).
    g.source.put(6, 20, 0, 0, yaw90);
    KilnCameraProfile pr_orbit = profile_of(6, 4, KILN_CAMERA_FREE_ORBIT);
    pr_orbit.offset_world_y = 2;
    pr_orbit.offset_local[2] = 1;  // 1 m forward in horse 6's local space -> +X when yaw90
    KilnCameraRequest q_orbit = follow_request(g, pr_orbit, 600);
    q_orbit.blend_in_ms = 0;
    q_orbit.blend_out_ms = 200;
    Result u_restart;
    CHECK(g.core.update(30, lease, KILN_CAMERA_RESTART_TIMELINE, &q_orbit, &on_done, &u_restart, kOnClient) == KILN_OK);
    g.frame(4);
    CHECK(near(g.position(), {21, 2, -4}, 1e-6));  // pivot (20+1, 2, 0) - 4*(0, 0, 1), stock orbit kept
    g.pre();
    CHECK(u_restart.seen && u_restart.r.ok && u_restart.r.revision == 3);

    // 3. End with blend_out_ms > 0 while target despawns mid-blend-out: smooth return to stock, zero refresh calls, Released.
    Result end_r;
    CHECK(g.core.end(30, lease, &on_done, &end_r, kOnClient) == KILN_OK);
    g.source.at.erase(6);  // target disappears before blend-out even starts
    const uint64_t calls_before_end = spy.calls;
    g.frame(1);  // release starts from (21, 2, -4)
    CHECK(spy.calls == calls_before_end && near(g.position(), {21, 2, -4}, 1e-6));
    g.frame(100);  // halfway from (21, 2, -4) to stock (0, 1.7, 0) -> (10.5, 1.85, -2)
    CHECK(spy.calls == calls_before_end && near(g.position(), {10.5, 1.85, -2}, 1e-5));
    g.frame(100);  // blend-out complete -> stock view
    CHECK(spy.calls == calls_before_end && g.pose_is_stock());
    g.pre();
    CHECK(end_r.seen && end_r.r.ok && g.core.live_leases() == 0 &&
          g.env.lines.back().rfind("ended lease=" + std::to_string(lease) + " rev=3 end=1", 0) == 0);

    // 4. Expired follow lease on ticked == 0 frames before Pre must NOT invoke refresh_ and must draw stock view.
    g.source.put(5, 30, 0, 0);
    Result r_exp;
    KilnCameraRequest q_short = follow_request(g, pr, 200);
    g.apply(30, q_short, &r_exp);
    g.pre();
    g.frame(4);  // T0
    CHECK(near(g.position(), {30, 2, -4}, 1e-6));
    g.pre();
    CHECK(r_exp.seen && r_exp.r.ok);
    const uint64_t calls_before_expiry = spy.calls;
    g.frame(200);  // now - T0 == 200 ms >= duration_ms: expired before Pre
    CHECK(spy.calls == calls_before_expiry && g.pose_is_stock());
    g.frame(16);  // still expired before Pre: still zero refresh calls
    CHECK(spy.calls == calls_before_expiry && g.pose_is_stock());
    g.pre();
    CHECK(g.core.live_leases() == 0 && g.env.lines.back().find("end=2") != std::string::npos);

    // An explicit target which happened to be local at apply must not follow a replacement local player.
    Result pinned;
    g.source.put(1, 8, 0, 0);
    g.source.put(2, 80, 0, 0);
    g.apply(30, follow_request(g, profile_of(1, 3, KILN_CAMERA_FREE_ORBIT)), &pinned);
    g.later(0);
    g.pre();
    CHECK(pinned.seen && pinned.r.ok && near(g.position(), {8, 0, -3}, 1e-6));
    g.world.id = 2;
    g.source.put(1, 9, 0, 0);
    g.frame(4);
    CHECK(near(g.position(), {9, 0, -3}, 1e-6));
    g.backend.set_refresh(nullptr, nullptr);
    g.source.put(1, 10, 0, 0);
    g.later(4);
    CHECK(near(g.position(), {10, 0, -3}, 1e-6));
    g.source.at.erase(1);
    g.later(4);
    g.pre();
    CHECK(g.pose_is_stock() && !g.core.live_leases());
}

}  // namespace

int main(int argc, char** argv) {
    // with a name: only that test (the red-first runs)
    const struct {
        const char* name;
        void (*fn)();
    } named[] = {{"limits", test_limits_and_safety},
                 {"far_follow", test_far_follow_and_world_bound},
                 {"drawn_then_ended", test_drawn_then_ended_before_pre},
                 {"recheck_before_write", test_recheck_before_write},
                 {"capture_fault", test_capture_fault_turns_writes_off},
                 {"capability_lost", test_capability_lost},
                 {"outcome_overrun", test_outcome_ring_overrun},
                 {"render_refresh", test_render_refresh_follow_target},
                 {"rejoin_blend", test_follow_rejoin_blend},
                 {"pre_teardown", test_follow_pre_teardown},
                 {"expired_staged", test_expired_staged_follow},
                 {"follow_transitions", test_follow_transitions_late_join_and_teardown}};
    if (argc > 1) {
        for (const auto& t : named)
            if (std::strcmp(argv[1], t.name) == 0) {
                t.fn();
                std::printf("camera render %s: PASS (%d checks)\n", t.name, checks);
                return 0;
            }
        std::fprintf(stderr, "no test %s\n", argv[1]);
        return 2;
    }
    test_math();
    test_timeline();
    test_lens_only();
    test_path_writes_only_the_pose();
    test_frame_must_confirm();
    test_no_frame_deadline();
    test_updates_and_timeline();
    test_blends_and_end();
    test_supersession();
    test_world_owner_and_fault();
    test_profile_geometry();
    test_shake();
    test_sampler();
    test_follow_camera();
    test_follow_refusals();
    test_shake_through_the_transaction();
    test_aim_pending_input();
    test_aim_interrupted_confirmation();
    test_aim_input_receipts();
    test_aim_too_carries_the_shown_pose();
    test_aim_too_refusals();
    test_aim_too_teardown();
    for (const auto& t : named) t.fn();
    std::printf("camera render: PASS (%d checks)\n", checks);
    return 0;
}
