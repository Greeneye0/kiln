// SPDX-License-Identifier: MIT
// kiln.camera's render path and client Pre on their own threads, built with -fsanitize=thread (run.sh): a render
// thread draws frames (select, the transaction, capture, get_visual) and another thread reads get_visual, while the
// main thread runs the client Pre (sampler, step, the core's deliveries) through applies of every kind, supersessions,
// ends, owner retirements and world changes. ThreadSanitizer fails the run on a data race; the checks below that the
// work happened and that nothing is left held. (After the reviewer's probe, dev.31 03-camera-client review.)
#define main render_tests_main
#include "render_test.cpp"
#undef main

#include <atomic>
#include <chrono>
#include <thread>

namespace {

struct RealClock : Clock {
    int64_t now_ns() const override {
        return std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now().time_since_epoch()).count();
    }
};

struct AtomicSource : SampleSource {
    std::atomic<int64_t> horse_x{static_cast<int64_t>(3.0 * kFixedOne)};
    Read read(uint32_t entity, EnginePose* out) override {
        if (entity != 1 && entity != 5) return Read::Absent;
        *out = EnginePose{};
        if (entity == 5) {
            out->position[0] = horse_x.load(std::memory_order_relaxed);
            out->position[2] = static_cast<int64_t>(4.0 * kFixedOne);
            const Quat q = yaw_q(0.5);
            out->rotation[0] = static_cast<float>(q.x);
            out->rotation[1] = static_cast<float>(q.y);
            out->rotation[2] = static_cast<float>(q.z);
            out->rotation[3] = static_cast<float>(q.w);
        } else {
            out->rotation[3] = 1.0f;
        }
        out->scale[0] = out->scale[1] = out->scale[2] = 1.0f;
        return Read::Ok;
    }
};

int concurrency_main() {
    RealClock clock;
    Env env;
    g_env = &env;
    Core core{&env};
    Frames frames{&clock};
    SampleBoard board;
    AtomicSource source;
    Sampler sampler{&source, &board, &clock};
    LocalPlayer world;
    LocalBackend backend{&core, &frames, &board, &clock, &world};
    FakeRenderer mem;
    RenderLayout layout;
    std::string why;
    CHECK(RenderLayout::make([](const char* n, int64_t* out) { auto it = kConstants.find(n); return it != kConstants.end() && (*out = it->second, true); }, &layout, &why));
    frames.set_layout(layout);
    frames.set_selection_hooked(true);
    backend.set_serving(kFeel);
    core.set_backend(KILN_CAMERA_LOCAL_VISUAL, &backend);
    core.set_writes(true);
    KilnHandle h = 0;
    CHECK(core.subscribe(7, &on_changed, nullptr, &h) == KILN_OK);
    std::memcpy(&mem.bytes[layout.client_world], &kWorld, 8);
    EnginePose stock{};
    metres_to_fixed(1.7, &stock.position[1]);
    stock.rotation[3] = 1;
    stock.scale[0] = stock.scale[1] = stock.scale[2] = 1;
    const float lens[4] = {16.f / 9.f, 0.1f, 1000.f, kNaturalFov};
    std::memcpy(&mem.bytes[layout.proj_aspect], lens, sizeof lens);
    sampler.world_started(1);
    core.world_started(kClient, 1);
    frames.world_started(1, kWorld);

    std::atomic<uint64_t> last_step{1};
    std::atomic<uint64_t> refreshes{0};
    struct RefreshCtx {
        Frames* frames;
        Sampler* sampler;
        LocalPlayer* world;
        LocalBackend* backend;
        std::atomic<uint64_t>* last_step;
        std::atomic<uint64_t>* refreshes;
    } rctx{&frames, &sampler, &world, &backend, &last_step, &refreshes};
    backend.set_refresh(
        [](uint32_t epoch, bool want_player, const uint32_t* targets, uint32_t n_targets, SampleSet* out, void* user) -> bool {
            auto* c = static_cast<RefreshCtx*>(user);
            if (!out || !epoch) return false;
            if (c->frames->epoch() != epoch) return false;
            if (c->sampler->faulted(epoch)) {
                c->backend->note_sample_fault(epoch);
                *out = SampleSet{};
                return true;
            }
            const uint32_t player = want_player ? c->world->local_player() : 0;
            c->sampler->sample_into(epoch, c->last_step->load(std::memory_order_acquire), player, targets, n_targets, out);
            if (c->frames->epoch() != epoch) return false;
            if (c->sampler->faulted(epoch)) c->backend->note_sample_fault(epoch);
            c->refreshes->fetch_add(1, std::memory_order_relaxed);
            return true;
        },
        &rctx);

    std::atomic<bool> run{true};
    std::atomic<uint64_t> drawn{0}, reads{0};
    std::thread render([&] {
        while (run.load()) {
            std::memcpy(&mem.bytes[layout.pose], &stock, kPoseValueBytes);
            float fov = kNaturalFov;
            Renderer r(mem, layout, mem.base());
            if (const uint64_t sel = frames.select(r)) backend.on_select(r, sel, &fov);
            std::memcpy(&mem.bytes[layout.sel_fov()], &fov, 4);
            std::memcpy(&mem.bytes[layout.proj_fov()], &fov, 4);
            frames.capture(r);
            KilnCameraVisual v{};
            v.size = sizeof v;
            frames.get_visual(&v);
            drawn.fetch_add(1);
            std::this_thread::sleep_for(std::chrono::microseconds(300));
        }
    });
    std::thread reader([&] {
        while (run.load()) {
            const auto latest = frames.latest_selection();
            if (latest) {
                Frames::Expected writes{};
                const auto id = frames.selection_for_draw(mem.base(), frames.epoch(), 1, latest - 1, &writes);
                if (id && (id < latest || writes.gen != 1 || !writes.wrote)) std::abort();
            }
            KilnCameraVisual v{};
            v.size = sizeof v;
            frames.get_visual(&v);
            reads.fetch_add(1);
            std::this_thread::yield();
        }
    });

    std::vector<KilnCameraKey> keys = {key(0, 0, 10, 0), key(500, 3, 10, 0)};
    constexpr int kRounds = 600;
    int kicked = 0;
    std::vector<Result> results(2 * kRounds);
    uint64_t step = 1;
    uint32_t epoch = 1;
    for (int i = 0; i < kRounds; ++i) {
        KilnCameraRequest q{};
        q.size = sizeof q;
        q.endpoint = KILN_CAMERA_LOCAL_VISUAL;
        q.duration_ms = 40 + (i % 7) * 10;
        q.profile.rotation[3] = 1;
        switch (i % 4) {
        case 0: q.parts = KILN_CAMERA_LENS, q.lens_source = KILN_CAMERA_LENS_CONSTANT, q.fov_y_degrees = 40.0f + static_cast<float>(i % 50); break;
        case 1: q.parts = KILN_CAMERA_PATH, q.keys = keys.data(), q.key_count = 2, q.duration_ms = 600, q.blend_out_ms = 30; break;
        case 2:
            q.parts = KILN_CAMERA_SHAKE | KILN_CAMERA_LENS, q.lens_source = KILN_CAMERA_LENS_CONSTANT, q.fov_y_degrees = 70;
            q.shake = KilnCameraShake{0.3f, 5.0f, 0, static_cast<uint32_t>(i)};
            break;
        case 3: q.parts = KILN_CAMERA_PROFILE, q.profile = profile_of((i % 8 == 3) ? 5 : 0, 3, KILN_CAMERA_FOLLOW_HEADING); break;
        }
        q.priority = -1000 + (i % 2000);
        KilnCameraLease lease = 0;
        core.apply(100 + i, &q, &lease, &on_done, &results[i], kOnClient);
        for (int k = 0; k < 6; ++k) {
            if (lease && k % 2) {  // pushed while it is drawn
                const KilnCameraKick push{sizeof(KilnCameraKick), {0.1f, -0.2f, 0}, 1, 2};
                uint32_t why = 0;
                if (core.kick(100 + i, lease, &push, &why, kOnClient) == KILN_OK && !why) ++kicked;
            }
            source.horse_x.store(static_cast<int64_t>((3.0 + 0.05 * (i * 6 + k)) * kFixedOne), std::memory_order_relaxed);
            uint32_t t[kSampleSlots];
            const uint32_t n = backend.targets(t, kSampleSlots - 1);
            last_step.store(++step, std::memory_order_release);
            const uint32_t live = frames.epoch();
            sampler.sample(live, step, 1, t, n);
            frames.set_sample_step(step);
            backend.step();
            core.pre(kClient);
            std::this_thread::sleep_for(std::chrono::microseconds(700));
        }
        if (lease && i % 5 == 0) core.end(100 + i, lease, &on_done, &results[kRounds + i], kOnClient);
        if (i % 97 == 0) core.owner_retiring(100 + i);
        if (i % 151 == 0) {  // a world change while the render thread draws
            core.world_stopping(kClient, epoch);
            last_step.store(0, std::memory_order_release);
            ++epoch;
            sampler.world_started(epoch);
            backend.set_serving(kFeel);
            core.world_started(kClient, epoch);
            frames.world_started(epoch, kWorld);
        }
    }
    // let the last leases end, then stop the threads
    for (int k = 0; k < 400 && core.live_leases(); ++k) {
        last_step.store(++step, std::memory_order_release);
        sampler.sample(frames.epoch(), step, 1, nullptr, 0);
        backend.step();
        core.pre(kClient);
        std::this_thread::sleep_for(std::chrono::milliseconds(2));
    }
    run.store(false);
    render.join();
    reader.join();
    int ok = 0;
    for (int i = 0; i < kRounds; ++i) ok += results[i].seen && results[i].r.ok;
    CHECK(drawn.load() > 1000 && reads.load() > 0 && refreshes.load() > 0);
    CHECK(ok > kRounds / 10);         // requests were drawn and confirmed while everything else went on
    CHECK(core.live_leases() == 0);   // nothing is left holding the camera
    CHECK(kicked > kRounds / 10);     // pushes went in while frames were drawn
    std::printf("camera concurrency: PASS (%llu frames, %llu refreshes, %d applied of %d, %zu events, %u plans held)\n",
                static_cast<unsigned long long>(drawn.load()), static_cast<unsigned long long>(refreshes.load()), ok, kRounds,
                env.lines.size(), backend.plans_held());
    return 0;
}

}  // namespace

int main() { return concurrency_main(); }
