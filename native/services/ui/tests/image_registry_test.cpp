// SPDX-License-Identifier: MIT
// kiln.ui's image registry (image_registry_core.h) over a fake GPU backend and a clock the test moves. image_registry_test.sh
// builds it twice: with ASan/UBSan, and with TSan (--tsan) for the threads case. What it proves:
//  - only frame_begin, on the render thread, touches what the backend writes (each texture's status and id): the fake
//    counts any other thread's touch, and its texture fields are plain memory TSan watches;
//  - admission counts live, freed-until-destroyed and parking images; a parked one holds no slot;
//  - at most kUploadsPerFrame textures a frame, in arrival order; a create that throws is tried again;
//  - an upload without a descriptor set is failed, never drawn, and (reloadable) can be parked and refilled;
//  - parking takes only idle reloadable images of the owner asking (not drawn or asked for kIdleMs and kIdleFrames), the
//    one used longest ago first; a parked image keeps its handle, size and opaque bounds, draws nothing and tells its
//    owner (at most every kWakeGapMs); a refill must be the same size and pixels;
//  - freeing works in every state, and every texture the registry made is destroyed by the backend and released;
//  - a lost device (the backend destroys every texture) re-creates live ones from their pixels, finishes retired ones;
//  - a session of many more distinct images than the budget keeps every handle, with per-frame work bounded by the
//    textures held, not the records kept.
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <mutex>
#include <new>
#include <random>
#include <string>
#include <thread>
#include <vector>

#include "fake_image_backend.h"
#include "image_registry_core.h"
#include "vk_external.h"

using namespace kui;
using namespace kui::imgreg;
using namespace kui::imgreg::test;

namespace {

int g_failures = 0;
void check(bool ok, const char* what) {
    if (ok) return;
    ++g_failures;
    std::fprintf(stderr, "FAIL: %s\n", what);
}

using Reg = Registry<FakeGpu>;

// ---- owners' wakes ----
std::mutex g_wake_mu;
std::vector<KilnHandle> g_woken;
void wake(KilnHandle h) {
    std::lock_guard lk(g_wake_mu);
    g_woken.push_back(h);
}
size_t woken(KilnHandle h) {
    std::lock_guard lk(g_wake_mu);
    return static_cast<size_t>(std::count(g_woken.begin(), g_woken.end(), h));
}

constexpr KilnOwner kOwner = 7, kOther = 8;

// One registry, its backend and clock: frame() is what the render thread does each frame (style_frame_begin, the draws,
// the backend's recording).
struct World {
    Backend b;
    Reg reg;
    uint64_t now = 1'000'000;
    KilnHandle next = 100;
    explicit World(size_t budget = img::kMaxImages) : reg(budget, FakeGpu{&b}) { b.render = std::this_thread::get_id(); }
    ~World() {
        for (FakeTex* t : b.live) delete t;  // the context's textures (ImGui's, not the registry's)
    }
    static std::vector<uint8_t> pixels(int w, int h, uint8_t seed) {
        std::vector<uint8_t> v(static_cast<size_t>(w) * h * 4);
        for (size_t i = 0; i < v.size(); ++i) v[i] = static_cast<uint8_t>(seed + i * 13);
        return v;
    }
    KilnHandle load(KilnOwner owner, int w, int h, uint8_t seed, bool reloadable, bool* full = nullptr) {
        auto px = pixels(w, h, seed);
        const uint64_t dg = reloadable ? digest(px.data(), px.size()) : 0;
        return reg.add_pixels(owner, next++, std::move(px), w, h, img::Rect{0, 0, w, h}, reloadable ? &wake : nullptr, dg, now, full);
    }
    Refill refill(KilnHandle h, int w, int hh, uint8_t seed) {
        auto px = pixels(w, hh, seed);
        const uint64_t dg = digest(px.data(), px.size());
        return reg.refill(h, std::move(px), w, hh, dg, now);
    }
    Reg::FrameNote frame(const std::vector<KilnHandle>& draws = {}, uint64_t step = 16) {
        now += step;
        Reg::FrameNote n;
        reg.frame_begin(&n);
        for (KilnHandle h : draws) {
            const auto d = reg.draw(h, now);
            if (d.wake) d.wake(h);
        }
        b.render_frame();
        return n;
    }
    void frames(int n, const std::vector<KilnHandle>& draws = {}, uint64_t step = 16) {
        for (int i = 0; i < n; ++i) frame(draws, step);
    }
    int32_t state(KilnHandle h) {
        const auto a = reg.state(h, now);
        if (a.wake) a.wake(h);
        return a.state;
    }
    bool drawn(KilnHandle h) {  // a draw now (counts as a use): whether it binds a texture
        const auto d = reg.draw(h, now);
        if (d.wake) d.wake(h);
        return d.tex != nullptr;
    }
    Residency res(KilnHandle h) const { return reg.peek(h).residency; }
};

// ---- the cases ----

void admission() {
    World w(8);
    std::vector<KilnHandle> hs;
    for (int i = 0; i < 8; ++i) hs.push_back(w.load(kOwner, 2, 2, static_cast<uint8_t>(i), false));
    bool full = false;
    check(w.load(kOwner, 2, 2, 9, false, &full) == 0 && full, "past the budget a load is refused (full)");
    check(w.reg.stats().slots == 8 && w.reg.stats().pending == 8, "eight waiting uploads hold eight slots");
    w.reg.free(hs[0]);  // never uploaded: nothing on the GPU, its slot goes now
    check(w.reg.room(), "a freed waiting image frees its slot at once");
    hs[0] = w.load(kOwner, 2, 2, 10, false);
    check(hs[0] != 0, "and a new one takes it");
    w.frames(3);
    check(w.reg.stats().textured == 8 && w.b.created == 8, "all eight uploaded");
    w.reg.free(hs[1]);  // textured: its texture still holds its set until the backend destroyed it
    check(!w.reg.room() && w.reg.stats().dying == 1, "a freed textured image costs its slot until destroyed");
    check(w.reg.state(hs[1], w.now).state == img::kUnknown, "a freed handle is unknown at once");
    w.frame();  // retired
    check(!w.reg.room(), "still dying while frames may use it");
    w.frames(3);
    check(w.reg.room() && w.reg.stats().dying == 0 && w.b.released == 1, "destroyed by the backend, then released");
    // render textures count; previews are records only, never refused
    check(w.reg.add_record(kOwner, w.next++, 64, 64, Kind::texture) != 0, "a render texture takes the last slot");
    full = false;
    check(w.reg.add_record(kOwner, w.next++, 64, 64, Kind::texture, &full) == 0 && full, "and the next one is refused");
    const KilnHandle pv = w.reg.add_record(kOwner, w.next++, 64, 64, Kind::preview);
    check(pv != 0, "a preview record is never refused");
    w.reg.resize_preview(pv, 32, 16);
    uint32_t pw = 0, ph = 0;
    check(w.reg.size(pv, &pw, &ph) && pw == 32 && ph == 16, "a preview is resized");
    check(w.b.foreign == 0, "no backend state touched off the render thread");
}

void uploads_per_frame() {
    World w;
    std::vector<KilnHandle> hs;
    for (int i = 0; i < 20; ++i) hs.push_back(w.load(kOwner, 1, 1, static_cast<uint8_t>(i), false));
    std::vector<size_t> per;
    for (int i = 0; i < 4; ++i) per.push_back(w.frame().uploads);
    check(per[0] == img::kUploadsPerFrame && per[1] == img::kUploadsPerFrame && per[2] == 4 && per[3] == 0,
          "at most kUploadsPerFrame textures a frame, the rest at the next frames");
    // arrival order: the first eight handles were created first
    bool ordered = true;
    for (size_t i = 0; i < w.b.live.size(); ++i) ordered = ordered && w.b.live[i]->rgba.size() == 4 && w.b.live[i]->rgba[0] == static_cast<uint8_t>(i);
    check(ordered, "uploads in arrival order");
    for (KilnHandle h : hs) check(w.reg.state(h, w.now).state == img::kReady, "every one ready");
    // a create that throws (out of memory) leaves the image waiting; the next frame tries again
    const KilnHandle late = w.load(kOwner, 1, 1, 99, false);
    w.b.throw_creates = 1;
    check(w.frame().uploads == 0 && w.reg.state(late, w.now).state == img::kWaiting, "a throwing create waits");
    w.frames(2);
    check(w.reg.state(late, w.now).state == img::kReady, "and is tried again");
}

void published_state() {
    World w;
    const KilnHandle h = w.load(kOwner, 4, 4, 1, false);
    check(w.reg.state(h, w.now).state == img::kWaiting && !w.drawn(h), "waiting before its upload");
    w.frame();  // created; the backend uploads it while recording
    check(w.reg.state(h, w.now).state == img::kWaiting && !w.drawn(h), "the backend's upload shows from the next frame on");
    w.frame();
    check(w.reg.state(h, w.now).state == img::kReady && w.drawn(h), "ready and drawn");
    // the backend changes a texture between frames: other threads see what the last frame_begin published
    w.b.live[0]->status = St::want_create;
    w.b.live[0]->id = 0;
    check(w.reg.state(h, w.now).state == img::kReady, "the published state, not the backend's field");
    w.frame();
    check(w.reg.state(h, w.now).state == img::kWaiting && !w.drawn(h), "published at the next frame's begin: waiting");
    w.frame();
    check(w.reg.state(h, w.now).state == img::kReady && w.drawn(h), "re-created by the backend: ready again");
    uint32_t iw = 0, ih = 0;
    img::Rect r;
    check(w.reg.size(h, &iw, &ih) && iw == 4 && ih == 4 && w.reg.opaque_rect(h, &r) && r.w() == 4, "size and opaque bounds");
    check(w.b.foreign == 0, "no backend state touched off the render thread");
}

// Exercise the same frame tracker as vk.cpp. Empty frames advance ImGui's
// UnusedFrames without waiting on the swapchain fence of the submitted draw.
VkResult VKAPI_CALL unfinished(VkDevice, VkFence) { return VK_NOT_READY; }
void pending_draw() {
    World w(3);
    vkext::Registry flights;
    const auto device = reinterpret_cast<VkDevice>(uintptr_t{1});
    const auto fence = reinterpret_cast<VkFence>(uintptr_t{2});
    const auto begin = [&] {
        w.now += 100;
        img::FrameProgress progress;
        flights.begin_frame(device, &progress);
        w.reg.frame_begin(nullptr, progress);
    };
    const auto empty = [&] {
        begin();
        w.b.render_frame();
        flights.end_frame(false);
    };
    const auto a = w.load(kOwner, 2, 2, 1, false);
    const auto b = w.load(kOwner, 2, 2, 2, true);
    const auto other = w.load(kOwner, 2, 2, 3, false);
    empty();
    begin();
    check(w.drawn(a) && w.drawn(b), "both pictures enter the submitted draw");
    w.reg.free(a);
    w.reg.free(other);
    w.b.render_frame();
    flights.submitted(device, fence, &unfinished);
    flights.end_frame(false);
    for (int i = 0; i < 32; ++i) empty();
    check(w.reg.park_idle(kOwner, w.now) == b, "idle picture can park while the GPU is behind");
    for (int i = 0; i < 6; ++i) empty();
    check(w.reg.stats().dying == 1 && w.res(b) == Residency::parking,
          "freed and parked pictures retain their descriptors until the draw fence signals");
    check(w.reg.stats().slots == 2 && w.b.released == 1,
          "only the unused texture releases its slot during a pending draw");
    flights.fence_waited(fence);
    for (int i = 0; i < 4; ++i) empty();
    check(w.reg.stats().slots == 0 && w.b.released == 3, "retirement drains after completion");
    check(w.refill(b, 2, 2, 2) == Refill::ok, "the parked handle still accepts its pixels");
    empty();
    begin();
    check(w.drawn(b), "the original picture draws under the same handle");
    w.reg.free(b);
    w.b.render_frame();
    flights.end_frame(true);  // a fault can hide the submit from the tracker
    for (int i = 0; i < 6; ++i) empty();
    check(w.reg.stats().dying == 1, "a faulted draw stays protected even without external textures");
    flights.forget_device(nullptr, device, "test device gone");
    w.b.lose_device();
    for (int i = 0; i < 4; ++i) empty();
    check(!w.reg.stats().slots && w.b.released == 4, "device teardown releases the faulted draw");
}

void no_descriptor_set() {
    World w;
    w.b.no_set = true;
    const KilnHandle plain = w.load(kOwner, 2, 2, 1, false);
    const KilnHandle art = w.load(kOwner, 2, 2, 2, true);
    w.frame();
    const auto note = w.frame();
    check(note.no_set, "the frame notes an upload without a descriptor set");
    check(w.reg.state(plain, w.now).state == img::kFailed && !w.drawn(plain), "failed, never drawn");
    check(!w.frame().no_set, "noted once");
    const size_t before = woken(art);
    check(w.state(art) == img::kFailed && woken(art) == before + 1, "a failed reloadable image tells its owner");
    w.state(art);
    check(woken(art) == before + 1, "at most every kWakeGapMs");
    w.now += kWakeGapMs;
    w.state(art);
    check(woken(art) == before + 2, "and again after it");
    check(!w.reg.park_failed(plain), "a plain image is never parked");
    check(w.reg.park_failed(art) && w.res(art) == Residency::parking, "a failed reloadable one gives its texture back");
    w.b.no_set = false;
    w.frames(4);
    check(w.res(art) == Residency::parked && w.reg.stats().parked == 1, "its texture destroyed: parked");
    check(w.refill(art, 2, 2, 2) == Refill::ok, "refilled with the same pixels");
    w.frames(2);
    check(w.reg.state(art, w.now).state == img::kReady && w.drawn(art), "and drawn under the same handle");

    // A paused renderer can miss the entire backoff. A failed texture, unlike an idle
    // drawable one, cannot be rescued by canceling retirement before the next frame.
    w.b.no_set = true;
    const KilnHandle paused = w.load(kOwner, 2, 2, 3, true);
    w.frames(2);
    check(w.reg.park_failed(paused), "failed before frames paused");
    w.b.no_set = false;
    w.now += 6000;
    check(w.refill(paused, 2, 2, 3) == Refill::ok, "refill accepted before retirement starts");
    w.frames(5);
    check(w.drawn(paused), "a refill before the next frame replaces a failed texture");

    // Nobody polls this upload after the device is recreated. The failed texture
    // must not keep the last usable slot while every other image stays in use.
    w.b.no_set = true;
    w.b.lose_device();
    w.frames(2);
    w.b.no_set = false;
    w.frames(40, {}, kIdleMs);
    check(w.reg.park_idle(kOwner, w.now) != 0, "an unobserved failed upload is reclaimable at pressure");
}

void parking_rules() {
    World w;
    const KilnHandle a = w.load(kOwner, 2, 2, 1, true);   // drawn every frame
    const KilnHandle b = w.load(kOwner, 2, 2, 2, true);   // idle
    const KilnHandle c = w.load(kOwner, 2, 2, 3, true);   // idle, used later than b
    const KilnHandle plain = w.load(kOwner, 2, 2, 4, false);
    const KilnHandle other = w.load(kOther, 2, 2, 5, true);
    w.frames(2, {a});
    w.now += 1;
    w.state(c);  // c used once more
    check(w.reg.park_idle(kOwner, w.now) == 0, "nothing idle yet");
    w.frames(10, {a}, kIdleMs);  // long enough in time, too few frames
    check(w.reg.park_idle(kOwner, w.now) == 0, "idle for kIdleMs but not kIdleFrames: kept");
    w.frames(static_cast<int>(kIdleFrames), {a});
    const KilnHandle first = w.reg.park_idle(kOwner, w.now);
    check(first == b, "the one used longest ago goes first");
    check(w.res(b) == Residency::parking && w.drawn(a), "parking; the drawn one stays");
    const KilnHandle second = w.reg.park_idle(kOwner, w.now);
    check(second == c, "then the next idle one");
    check(w.reg.park_idle(kOwner, w.now) == 0, "never one drawn recently, a plain image or another owner's");
    check(w.res(plain) == Residency::resident && w.res(other) == Residency::resident && w.res(a) == Residency::resident,
          "the others stay resident");
    // a parking image counts until its texture is destroyed; parked, it holds no slot
    const size_t slots = w.reg.stats().slots;
    w.frame({a});
    check(w.reg.stats().slots == slots, "still costs its slot while the backend destroys it");
    w.frames(3, {a});
    check(w.res(b) == Residency::parked && w.reg.stats().slots == slots - 2 && w.reg.stats().parked == 2, "parked: no slot");
    // a parked image keeps its handle, size and opaque bounds; drawn, it binds nothing and tells its owner once a gap
    uint32_t iw = 0, ih = 0;
    img::Rect r;
    check(w.reg.size(b, &iw, &ih) && iw == 2 && w.reg.opaque_rect(b, &r) && r.w() == 2, "its size and opaque bounds stay");
    const size_t before = woken(b);
    check(!w.drawn(b) && woken(b) == before + 1 && w.reg.state(b, w.now).state == img::kWaiting, "draws nothing, tells, waits");
    check(!w.drawn(b) && woken(b) == before + 1, "told at most every kWakeGapMs");
    const Peek p = w.reg.peek(b);
    check(p.residency == Residency::parked && p.reloadable && woken(b) == before + 1, "a peek neither tells nor counts");
}

void refills() {
    World w(4);
    const KilnHandle a = w.load(kOwner, 2, 2, 1, true);
    const KilnHandle b = w.load(kOwner, 2, 2, 2, true);
    const KilnHandle plain = w.load(kOwner, 2, 2, 3, false);
    w.frames(40, {}, kIdleMs);
    check(w.refill(plain, 2, 2, 3) == Refill::unsupported, "a plain image is not refilled");
    check(w.refill(999999, 2, 2, 3) == Refill::unknown, "nor an unknown handle");
    check(w.refill(a, 2, 2, 1) == Refill::ok && w.b.created == 3, "a resident one: nothing to do");
    // parked, then refilled with other pixels or another size: refused for good
    check(w.reg.park_idle(kOwner, w.now) == a, "park a");
    check(w.refill(a, 2, 2, 9) == Refill::mismatch, "other pixels are refused");
    check(w.refill(a, 4, 4, 1) == Refill::mismatch, "another size is refused");
    // refilled before frame_begin retired it: the texture stays, nothing to upload
    check(w.refill(a, 2, 2, 1) == Refill::ok && w.res(a) == Residency::resident, "a refill before retirement cancels it");
    w.frame();
    check(w.b.created == 3 && w.reg.state(a, w.now).state == img::kReady && w.drawn(a), "the same texture draws again");
    // refilled while its old texture is still being destroyed: the new one waits for that, keeping the slot
    w.frames(40, {b}, kIdleMs);
    check(w.reg.park_idle(kOwner, w.now) == a, "park a again");
    w.frame();  // retired: dying now
    check(w.refill(a, 2, 2, 1) == Refill::ok, "refilled while dying");
    check(w.reg.stats().slots == 3, "one slot all along");
    w.frame();
    check(w.b.created == 3, "no new texture while the old one is still there");
    w.frames(4);
    check(w.b.created == 4 && w.reg.state(a, w.now).state == img::kReady && w.drawn(a), "then a new one, under the same handle");
    // parked with the overlay full: try again later
    w.frames(40, {}, kIdleMs);
    check(w.reg.park_idle(kOwner, w.now) == b, "park b");
    w.frames(4);
    check(w.res(b) == Residency::parked, "b parked");
    const KilnHandle f1 = w.load(kOwner, 1, 1, 7, false), f2 = w.load(kOwner, 1, 1, 8, false);
    check(f1 && f2 && !w.reg.room(), "the overlay is full again");
    check(w.refill(b, 2, 2, 2) == Refill::room && w.res(b) == Residency::parked, "a refill waits for room");
    w.reg.free(f2);
    check(w.refill(b, 2, 2, 2) == Refill::ok, "and goes in once there is");
    w.frames(2);
    check(w.reg.state(b, w.now).state == img::kReady, "b ready again");
    check(w.reg.stats().refills == 3 && w.reg.stats().parks == 3, "counted");
}

void frees_in_every_state() {
    World w;
    auto idle = [&] { w.frames(static_cast<int>(kIdleFrames) + 1, {}, kIdleMs); };
    // uploaded without a descriptor set
    w.b.no_set = true;
    const KilnHandle failed = w.load(kOwner, 2, 2, 6, false);
    w.frames(2);
    check(w.reg.state(failed, w.now).state == img::kFailed, "one failed");
    w.b.no_set = false;
    // waiting for its upload
    const KilnHandle pending = w.load(kOwner, 2, 2, 1, true);
    w.reg.free(pending);
    // textured, then parking (retire not done yet)
    const KilnHandle parking = w.load(kOwner, 2, 2, 2, true);
    const KilnHandle dying = w.load(kOwner, 2, 2, 3, true);
    const KilnHandle parked = w.load(kOwner, 2, 2, 4, true);
    const KilnHandle refilled = w.load(kOwner, 2, 2, 5, true);
    const KilnHandle textured = w.load(kOwner, 2, 2, 7, false);
    w.frames(2);
    idle();
    check(w.reg.park_idle(kOwner, w.now) != 0 && w.reg.park_idle(kOwner, w.now) != 0 && w.reg.park_idle(kOwner, w.now) != 0 &&
              w.reg.park_idle(kOwner, w.now) != 0,
          "four parked");
    w.reg.free(parking);  // retire pending
    w.frame();            // the rest retired
    w.reg.free(dying);    // its texture dying
    check(w.refill(refilled, 2, 2, 5) == Refill::ok, "refilled while its texture dies");
    w.frames(4);
    check(w.res(parked) == Residency::parked, "one parked");
    w.reg.free(parked);
    w.frame();
    w.reg.free(refilled);  // its new texture just made
    w.reg.free(failed);
    w.reg.free(textured);
    w.frames(6);
    const Stats s = w.reg.stats();
    check(s.live == 0 && s.parked == 0 && s.dying == 0 && s.slots == 0 && s.pending == 0 && s.textured == 0, "nothing left");
    check(w.b.live.empty() && w.b.created == w.b.released, "every texture made was destroyed and released");
    check(w.reg.state(parked, w.now).state == img::kUnknown && w.refill(parked, 2, 2, 4) == Refill::unknown, "freed handles stay gone");
    check(w.b.foreign == 0, "no backend state touched off the render thread");
}

void lost_device() {
    World w;
    const KilnHandle live = w.load(kOwner, 2, 2, 1, true);
    const KilnHandle retiring = w.load(kOwner, 2, 2, 2, true);
    const KilnHandle parked = w.load(kOwner, 2, 2, 3, true);
    const KilnHandle freed = w.load(kOwner, 2, 2, 4, false);
    w.frames(2);
    w.frames(static_cast<int>(kIdleFrames) + 1, {live}, kIdleMs);
    check(w.reg.park_idle(kOwner, w.now) == retiring && w.reg.park_idle(kOwner, w.now) == parked, "two parked");
    w.frames(4, {live});
    check(w.res(parked) == Residency::parked, "one parked before the loss");
    w.frames(static_cast<int>(kIdleFrames) + 1, {live}, kIdleMs);
    check(w.refill(retiring, 2, 2, 2) == Refill::ok, "retiring refilled");
    w.frames(2, {live});
    w.frames(static_cast<int>(kIdleFrames) + 1, {live}, kIdleMs);
    check(w.reg.park_idle(kOwner, w.now) == retiring, "retiring parked again");
    w.frame({live});  // its texture retired: the backend has not destroyed it yet
    w.reg.free(freed);  // its texture is not even retired yet
    // the device goes (ImGui_ImplVulkan_Shutdown under vk.cpp's lock), then the next frame
    w.b.lose_device();
    w.now += 16;
    w.reg.frame_begin();
    check(w.reg.state(live, w.now).state == img::kWaiting && !w.drawn(live), "a live texture waits for its re-creation");
    w.b.render_frame();
    w.frame({live});
    check(w.reg.state(live, w.now).state == img::kReady && w.drawn(live), "and draws again, same handle");
    check(w.res(retiring) == Residency::parked && w.res(parked) == Residency::parked, "retired ones finished, parked stay");
    w.frame({live});
    check(w.reg.stats().dying == 0 && w.b.live.size() == 1, "the freed one's texture released too");
    check(w.refill(parked, 2, 2, 3) == Refill::ok, "a parked one refills on the new device");
    w.frames(2, {live});
    check(w.reg.state(parked, w.now).state == img::kReady, "and is ready");
}

// Many more distinct reloadable images over a session than the budget: every handle stays usable (drawn again, it
// reloads), what is resident stays under the budget, and per-frame work follows the textures held, not the records.
void long_session() {
    constexpr size_t kBudget = 32, kImages = 5000;
    World w(kBudget);
    std::vector<KilnHandle> hs;
    size_t refused = 0, max_state_calls = 0, max_slots = 0;
    for (size_t i = 0; i < kImages; ++i) {
        KilnHandle h = w.load(kOwner, 4, 4, static_cast<uint8_t>(i), true);
        if (!h) {  // full: an owner parks its idle picture, then loads
            if (!w.reg.park_idle(kOwner, w.now)) ++refused;
            w.frames(4, {}, 1);
            h = w.load(kOwner, 4, 4, static_cast<uint8_t>(i), true);
        }
        if (h) hs.push_back(h);
        const size_t calls = w.b.state_calls;
        w.frame({h}, kIdleMs / kIdleFrames + 1);
        max_state_calls = std::max(max_state_calls, w.b.state_calls - calls);
        max_slots = std::max(max_slots, w.reg.stats().slots);
    }
    const Stats s = w.reg.stats();
    check(hs.size() == kImages && refused == 0, "every distinct image got a handle");
    check(max_slots <= kBudget && s.textured <= kBudget, "resident images stay under the budget");
    check(max_state_calls <= kBudget, "per-frame work follows the textures held, not the records kept");
    check(s.live == kImages && s.parked + s.textured + s.pending >= kImages - kBudget, "every handle kept, most parked");
    // the first handle, parked long ago, draws again after a refill
    const KilnHandle first = hs.front();
    check(w.res(first) == Residency::parked && !w.drawn(first) && woken(first) >= 1, "an old handle tells its owner");
    while (!w.reg.room()) {
        w.reg.park_idle(kOwner, w.now);
        w.frames(4, {}, 1);
    }
    check(w.refill(first, 4, 4, 0) == Refill::ok, "refilled");
    w.frames(2);
    check(w.drawn(first), "and drawn under its first handle");
    std::printf("  long session: %zu handles, %zu parked, %zu textured; records %zu bytes, textures %zu bytes, waiting pixels "
                "%zu bytes; %llu parks, %llu refills, %llu uploads\n",
                s.live, s.parked, s.textured, s.record_bytes, s.texture_bytes, s.pending_bytes,
                static_cast<unsigned long long>(s.parks), static_cast<unsigned long long>(s.refills),
                static_cast<unsigned long long>(s.uploads));
}

// Threads (TSan): the render thread runs frames (frame_begin, draws, the backend's recording, now and then a lost device)
// while others load, free, ask, peek, park and refill, as mods, image_state's callers and the theme's worker do.
void threads() {
    constexpr size_t kChurn = 16, kStable = 32;
    World w(64);
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> clock{w.now};
    std::vector<std::atomic<KilnHandle>> slots(kChurn + kStable);
    std::vector<uint8_t> seeds(kChurn + kStable);
    for (auto& s : slots) s = 0;
    std::mutex load_mu;  // World::next
    auto load = [&](KilnOwner owner, uint8_t seed, bool reloadable) {
        auto px = World::pixels(4, 4, seed);
        const uint64_t dg = reloadable ? digest(px.data(), px.size()) : 0;
        std::lock_guard lk(load_mu);
        return w.reg.add_pixels(owner, w.next++, std::move(px), 4, 4, img::Rect{0, 0, 4, 4}, reloadable ? &wake : nullptr, dg,
                                clock.load());
    };
    for (size_t i = kChurn; i < slots.size(); ++i) {  // pictures kept for the session, some drawn rarely
        seeds[i] = static_cast<uint8_t>(i * 5 + 1);
        slots[i] = load(kOwner, seeds[i], true);
    }
    std::vector<std::thread> ts;
    ts.emplace_back([&] {  // a mod loading and freeing images
        std::mt19937 rng(1);
        while (!stop) {
            const size_t i = rng() % kChurn;
            const KilnHandle old = slots[i].exchange(load(rng() % 2 ? kOwner : kOther, static_cast<uint8_t>(rng()), rng() % 3 == 0));
            if (old) w.reg.free(old);
            std::this_thread::sleep_for(std::chrono::microseconds(300));
        }
    });
    ts.emplace_back([&] {  // image_state, image_size, opaque bounds and peeks from any thread
        while (!stop)
            for (size_t i = 0; i < kChurn + 8; ++i) {
                const KilnHandle h = slots[i].load();
                const auto a = w.reg.state(h, clock.load());
                if (a.wake) a.wake(h);
                uint32_t iw, ih;
                w.reg.size(h, &iw, &ih);
                img::Rect r;
                w.reg.opaque_rect(h, &r);
                w.reg.peek(h);
            }
    });
    ts.emplace_back([&] {  // the owner (the theme's worker): parks idle pictures, refills the ones drawn again
        while (!stop) {
            w.reg.park_idle(kOwner, clock.load());
            w.reg.park_idle(kOther, clock.load());
            for (size_t i = kChurn; i < slots.size(); ++i) {
                const KilnHandle h = slots[i].load();
                if (w.reg.peek(h).residency == Residency::resident) continue;
                auto px = World::pixels(4, 4, seeds[i]);
                const uint64_t dg = digest(px.data(), px.size());
                w.reg.refill(h, std::move(px), 4, 4, dg, clock.load());
            }
            w.reg.stats();
            std::this_thread::sleep_for(std::chrono::microseconds(500));
        }
    });
    const auto end = std::chrono::steady_clock::now() + std::chrono::seconds(20);
    size_t frames = 0;
    while (frames < 2000 && std::chrono::steady_clock::now() < end) {
        clock += 50;
        w.now = clock.load();
        std::vector<KilnHandle> draws;
        for (size_t i = 0; i < kChurn; i += 2) draws.push_back(slots[i].load());
        for (size_t i = kChurn; i < slots.size(); i += 4) draws.push_back(slots[i].load());  // every frame
        draws.push_back(slots[kChurn + (frames / 4) % kStable].load());                       // each now and then
        w.frame(draws, 0);
        if (++frames % 97 == 0) w.b.lose_device();
        std::this_thread::sleep_for(std::chrono::microseconds(200));
    }
    stop = true;
    for (auto& t : ts) t.join();
    const Stats mid = w.reg.stats();
    for (auto& s : slots)
        if (const KilnHandle h = s.exchange(0)) w.reg.free(h);
    for (int i = 0; i < 8; ++i) w.frame();
    const Stats s = w.reg.stats();
    check(mid.parks > 0 && mid.refills > 0 && mid.wakes > 0, "pictures were parked, drawn again and refilled meanwhile");
    check(s.live == 0 && s.dying == 0 && w.b.live.empty(), "after the threads: everything freed and released");
    check(w.b.foreign == 0, "no backend state touched off the render thread");
    check(w.b.created == w.b.released && w.b.created > 0, "every texture made was released");
    std::printf("  threads: %zu frames, %zu textures made, %llu parks, %llu refills, %llu wakes\n", frames, w.b.created,
                static_cast<unsigned long long>(s.parks), static_cast<unsigned long long>(s.refills),
                static_cast<unsigned long long>(s.wakes));
}

}  // namespace

int main(int argc, char** argv) {
    struct Case {
        const char* name;
        void (*fn)();
    };
    const Case cases[] = {
        {"admission counts live, dying and parking images", &admission},
        {"uploads per frame, in order, retried after a throw", &uploads_per_frame},
        {"other threads see the state published at the frame's begin", &published_state},
        {"a pending draw protects freed and parked textures through empty frames", &pending_draw},
        {"an upload without a descriptor set fails, and can be parked and refilled", &no_descriptor_set},
        {"only idle reloadable images of the owner are parked, oldest use first", &parking_rules},
        {"refills: same size and pixels only, cancel, wait for the old texture, room", &refills},
        {"frees in every state release every texture", &frees_in_every_state},
        {"a lost device re-creates live textures and finishes retired ones", &lost_device},
        {"a long session of many distinct images keeps every handle", &long_session},
        {"threads against the render thread", &threads},
    };
    const std::string only = argc > 1 ? argv[1] : "";
    for (const Case& c : cases) {
        if (!only.empty() && only != "all" && std::string(c.name).find(only) == std::string::npos) continue;
        const int before = g_failures;
        c.fn();
        std::printf("%s  %s\n", g_failures == before ? "ok  " : "FAIL", c.name);
    }
    std::printf("image_registry_test: %s (%d failed checks)\n", g_failures ? "FAILED" : "passed", g_failures);
    return g_failures ? 1 : 0;
}
