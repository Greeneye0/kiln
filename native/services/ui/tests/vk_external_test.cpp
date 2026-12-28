// SPDX-License-Identifier: MIT
// Linux host only (kiln#167 step 3): the overlay's external images (vk_external.h) over a fake Vulkan: register and
// release, the view and descriptor set made on the overlay's device, the last overlay frame that sampled a texture and
// when its submission completed (fences polled from another thread too), drain before reuse, a texture of another
// device, the budget, swapchain recreation and device loss (drop all), a faulted frame. No game, GPU or Wine.
#include <cstdio>
#include <cstring>
#include <set>
#include <thread>
#include <vector>
#include "../vk_external.h"

static int checks = 0, failures = 0;
#define CHECK(x) do { ++checks; if (!(x)) { ++failures; std::printf("FAIL line %d: %s\n", __LINE__, #x); } } while (0)

using namespace kui::vkext;

namespace fake {
std::set<uint64_t> signalled;  // fences whose work completed
VkResult VKAPI_CALL fence_status(VkDevice, VkFence fence) {
    return signalled.count(reinterpret_cast<uint64_t>(fence)) ? VK_SUCCESS : VK_NOT_READY;
}
bool lost = false;
VkResult VKAPI_CALL lost_status(VkDevice, VkFence) { return lost ? VK_ERROR_DEVICE_LOST : VK_NOT_READY; }
}  // namespace fake

template <class T> static T handle(uint64_t v) { return reinterpret_cast<T>(v); }

struct FakeOps final : Ops {
    VkDevice dev;
    bool fail_view = false, fail_set = false;
    uint64_t next = 0x100;
    std::set<uint64_t> views, sets;  // live
    std::vector<VkImageViewCreateInfo> made;
    std::vector<VkImageLayout> layouts;
    explicit FakeOps(uint64_t d) : dev(handle<VkDevice>(d)) {}
    VkDevice device() const override { return dev; }
    bool create_view(const VkImageViewCreateInfo& info, VkImageView* out) override {
        if (fail_view) return false;
        made.push_back(info);
        *out = handle<VkImageView>(++next);
        views.insert(next);
        return true;
    }
    void destroy_view(VkImageView v) override { CHECK(views.erase(reinterpret_cast<uint64_t>(v)) == 1); }
    uint64_t add_texture(VkImageView, VkImageLayout layout) override {
        if (fail_set) return 0;
        layouts.push_back(layout);
        sets.insert(++next);
        return next;
    }
    void remove_texture(uint64_t set) override { CHECK(sets.erase(set) == 1); }
};

static Desc desc(uint64_t image, uint64_t device = 0xD1, VkFormat format = VK_FORMAT_R8G8B8A8_UNORM) {
    Desc d;
    d.device = handle<VkDevice>(device);
    d.image = handle<VkImage>(image);
    d.view_info.viewType = VK_IMAGE_VIEW_TYPE_2D;
    d.view_info.format = format;
    d.view_info.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    d.format = format;
    d.extent = {320, 240};
    return d;
}

// One overlay frame that samples `ids`, submitted with `fence` (0: nothing to submit).
static uint64_t frame(Registry& r, FakeOps& ops, std::initializer_list<uint64_t> ids, uint64_t fence) {
    r.collect(ops);
    r.prepare(ops);
    const uint64_t serial = r.begin_frame(ops.dev);
    for (const uint64_t id : ids) {
        uint64_t set = 0;
        CHECK(r.sample(id, &set) && set);
    }
    if (fence) r.submitted(ops.dev, handle<VkFence>(fence), &fake::fence_status);
    r.end_frame(false);
    return serial;
}

static void register_and_draw() {
    Registry r;
    FakeOps ops(0xD1);
    CHECK(!r.add(desc(0)) && r.size() == 0);  // no image
    Desc bad = desc(0x1);
    bad.view_info.format = VK_FORMAT_UNDEFINED;
    CHECK(!r.add(bad));  // a view of its own needs a format
    const uint64_t a = r.add(desc(0xA));
    CHECK(a && r.state(a) == State::pending && r.work());
    uint64_t set = 0;
    // outside a frame, and before the overlay made its view and set: nothing to draw
    CHECK(!r.sample(a, &set));
    r.begin_frame(ops.dev);
    CHECK(!r.sample(a, &set) && !r.sampled());
    r.end_frame(false);
    r.prepare(ops);
    CHECK(r.state(a) == State::ready && ops.views.size() == 1 && ops.sets.size() == 1 && !r.work());
    CHECK(ops.made[0].image == handle<VkImage>(0xA) && ops.made[0].format == VK_FORMAT_R8G8B8A8_UNORM);
    CHECK(ops.made[0].sType == VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO && ops.made[0].viewType == VK_IMAGE_VIEW_TYPE_2D);
    CHECK(ops.layouts[0] == VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL);
    CHECK(r.last_use(a) == 0 && r.idle(a) && r.done(0));
    // a frame samples it: its marker is that frame's, in flight until the fence signals
    const uint64_t s1 = frame(r, ops, {a}, 0xF1);
    CHECK(r.last_use(a) == s1 && !r.done(s1) && !r.idle(a));
    fake::signalled.insert(0xF1);
    CHECK(r.done(s1) && r.idle(a));
    // a frame that is built but not submitted (nothing visible) is done at once
    const uint64_t s2 = frame(r, ops, {a}, 0);
    CHECK(r.last_use(a) == s2 && r.done(s2));
    // a later frame done does not make an earlier one in flight done (conservative)
    const uint64_t s3 = frame(r, ops, {a}, 0xF3);
    const uint64_t s4 = frame(r, ops, {}, 0xF4);
    fake::signalled.insert(0xF4);
    CHECK(!r.done(s3) && !r.done(s4) && r.last_use(a) == s3);
    // the overlay waited the fence before reusing it: complete
    r.fence_waited(handle<VkFence>(0xF3));
    CHECK(r.done(s3) && r.done(s4) && r.idle(a));
    // a borrowed view: no view made, none destroyed
    Desc borrowed = desc(0xB);
    borrowed.view = handle<VkImageView>(0x77);
    const uint64_t b = r.add(borrowed);
    r.prepare(ops);
    CHECK(r.state(b) == State::ready && ops.views.size() == 1 && ops.sets.size() == 2);
    r.release(b);
    r.collect(ops);
    CHECK(r.gone(b) && ops.sets.size() == 1 && ops.views.size() == 1);
    r.release(a);
    CHECK(r.state(a) == State::unknown && !r.gone(a));  // never drawn again; its view and set go at the next collect
    uint64_t unused = 0;
    r.begin_frame(ops.dev);
    CHECK(!r.sample(a, &unused));
    r.end_frame(false);
    r.collect(ops);
    CHECK(r.gone(a) && ops.views.empty() && ops.sets.empty() && r.size() == 0);
    r.release(a);  // idempotent
    CHECK(r.gone(a));
}

// The owner's rule: release only after its last use is done; the view and set are destroyed only then.
static void drain_before_release() {
    Registry r;
    FakeOps ops(0xD1);
    const uint64_t a = r.add(desc(0xA));
    r.prepare(ops);
    const uint64_t s = frame(r, ops, {a}, 0x2F1);
    r.release(a);
    r.collect(ops);
    CHECK(!r.gone(a) && ops.sets.size() == 1);  // its frame is still in flight: nothing destroyed
    CHECK(r.last_use(a) == s);
    fake::signalled.insert(0x2F1);
    r.collect(ops);
    CHECK(r.gone(a) && ops.sets.empty() && ops.views.empty());
}

// The overlay's completion is polled from another thread (the game's recording thread) while frames go on.
static void polled_from_another_thread() {
    Registry r;
    FakeOps ops(0xD1);
    const uint64_t a = r.add(desc(0xA));
    r.prepare(ops);
    uint64_t serials[64] = {};
    std::thread overlay([&] {
        for (int n = 0; n != 64; ++n) {
            serials[n] = r.begin_frame(ops.dev);
            uint64_t set = 0;
            r.sample(a, &set);
            r.submitted(ops.dev, handle<VkFence>(0x3000 + n), &fake::fence_status);
            r.end_frame(false);
        }
    });
    for (int n = 0; n != 200; ++n) (void)r.idle(a);
    overlay.join();
    CHECK(!r.idle(a));
    for (int n = 0; n != 63; ++n) fake::signalled.insert(0x3000 + n);
    CHECK(!r.idle(a) && r.done(serials[62]));
    fake::signalled.insert(0x3000 + 63);
    CHECK(r.idle(a));
}

static void failures_and_device() {
    Registry r;
    FakeOps ops(0xD1);
    // another device's image never gets a view or set here
    const uint64_t other = r.add(desc(0xC, 0xD2));
    r.prepare(ops);
    char why[112];
    CHECK(r.state(other, &why) == State::failed && std::strstr(why, "not on the device") && ops.views.empty());
    // the image's device unknown (VK_NULL_HANDLE): not checked
    const uint64_t any = r.add(desc(0xE, 0));
    r.prepare(ops);
    CHECK(r.state(any) == State::ready);
    r.release(any);
    r.collect(ops);
    // vkCreateImageView failed / the pool had no set: failed, with the reason, and nothing leaks
    ops.fail_view = true;
    const uint64_t v = r.add(desc(0xF));
    r.prepare(ops);
    CHECK(r.state(v, &why) == State::failed && std::strstr(why, "vkCreateImageView"));
    ops.fail_view = false;
    ops.fail_set = true;
    const uint64_t s = r.add(desc(0x10));
    r.prepare(ops);
    CHECK(r.state(s, &why) == State::failed && std::strstr(why, "descriptor set") && ops.views.empty()); // freed before any later poll
    ops.fail_set = false;
    r.collect(ops);
    CHECK(ops.views.empty());  // the failed texture's view is destroyed (never sampled)
    r.release(other); r.release(v); r.release(s);
    r.collect(ops);
    CHECK(r.size() == 0);
    // the budget: kMaxExternal at once, released ones counted until gone
    std::vector<uint64_t> ids;
    for (uint32_t n = 0; n != kMaxExternal; ++n) ids.push_back(r.add(desc(0x100 + n)));
    CHECK(ids.back() && !r.add(desc(0x999)));
    r.prepare(ops);
    r.release(ids[0]);
    CHECK(!r.add(desc(0x999)));
    r.collect(ops);
    CHECK(r.add(desc(0x999)));
    // render textures have a share of their own (kTextureSets): neither takes from the other, and the pool never runs out
    auto own = desc(0x2000);
    own.counted = false;
    for (uint32_t n = 0; n != kui::img::kTextureSets; ++n) {
        ids.push_back(r.add(own));
        CHECK(ids.back());
    }
    CHECK(!r.add(own));
    for (const auto id : ids) r.release(id);
    r.collect(ops);
    CHECK(r.add(own));
}

// Swapchain recreation and device loss: every texture drops (owners register their images again), never a crash.
static void drop_and_device_loss() {
    Registry r;
    FakeOps ops(0xD1);
    const uint64_t a = r.add(desc(0xA)), b = r.add(desc(0xB));
    r.prepare(ops);
    const uint64_t s = frame(r, ops, {a, b}, 0x4F1);
    const uint64_t gen = r.generation();
    r.drop_all("the game's swapchain was recreated");
    char why[112];
    CHECK(r.generation() != gen && r.state(a, &why) == State::dropped && std::strstr(why, "swapchain"));
    uint64_t set = 0;
    r.begin_frame(ops.dev);
    CHECK(!r.sample(a, &set) && !r.sample(b, &set));
    r.end_frame(false);
    r.collect(ops);
    CHECK(ops.sets.size() == 2);  // frame s still in flight: kept
    fake::signalled.insert(0x4F1);
    r.collect(ops);
    CHECK(ops.sets.empty() && ops.views.empty() && !r.gone(a));  // the owner still has to release
    CHECK(r.done(s));
    // registered again: drawn again
    const uint64_t a2 = r.add(desc(0xA));
    r.prepare(ops);
    CHECK(r.state(a2) == State::ready);
    r.release(a); r.release(b);
    CHECK(r.gone(a) && r.gone(b));
    // a frame that faulted after its submit may be on the GPU: its use is held until the device goes
    const uint64_t f = r.begin_frame(ops.dev);
    CHECK(r.sample(a2, &set));
    r.end_frame(true);
    CHECK(!r.done(f) && !r.idle(a2));
    // a lost device completes every fence; the device going drops its textures and destroys what was made on it
    const uint64_t s2 = frame(r, ops, {a2}, 0x4F2);
    fake::lost = true;
    Registry lostr;
    const uint64_t l = lostr.add(desc(0xA));
    lostr.prepare(ops);
    lostr.begin_frame(ops.dev);
    lostr.sample(l, &set);
    lostr.submitted(ops.dev, handle<VkFence>(0x4F9), &fake::lost_status);
    lostr.end_frame(false);
    CHECK(lostr.idle(l));
    fake::lost = false;
    lostr.forget_device(&ops, ops.dev, "the overlay's Vulkan device went away");
    lostr.release(l);
    CHECK(lostr.gone(l));
    r.forget_device(&ops, ops.dev, "the overlay's Vulkan device went away");
    CHECK(r.state(a2, &why) == State::dropped && std::strstr(why, "device went away") && r.done(s2) && r.done(f) && r.idle(a2));
    CHECK(ops.sets.empty() && ops.views.empty());
    r.release(a2);
    CHECK(r.gone(a2) && r.size() == 0);
}

// Released while the overlay is still making its view: what was made is destroyed, never drawn.
static void release_during_prepare() {
    struct SlowOps final : Ops {
        FakeOps inner{0xD1};
        Registry* r = nullptr;
        uint64_t id = 0;
        VkDevice device() const override { return inner.device(); }
        bool create_view(const VkImageViewCreateInfo& i, VkImageView* out) override {
            r->release(id);  // another thread releases it now
            return inner.create_view(i, out);
        }
        void destroy_view(VkImageView v) override { inner.destroy_view(v); }
        uint64_t add_texture(VkImageView v, VkImageLayout l) override { return inner.add_texture(v, l); }
        void remove_texture(uint64_t s) override { inner.remove_texture(s); }
    } ops;
    Registry r;
    ops.r = &r;
    ops.id = r.add(desc(0xA));
    r.prepare(ops);
    CHECK(r.state(ops.id) == State::unknown && !r.gone(ops.id));
    r.collect(ops);
    CHECK(r.gone(ops.id) && ops.inner.views.empty() && ops.inner.sets.empty());
}

namespace fake {
int wait_calls = 0;
VkResult VKAPI_CALL timeout_then_signal(VkDevice, uint32_t count, const VkFence* fences, VkBool32 all, uint64_t) {
    CHECK(count == 1 && all == VK_TRUE);
    if (++wait_calls == 1) return VK_TIMEOUT;
    signalled.insert(reinterpret_cast<uint64_t>(fences[0]));
    return VK_SUCCESS;
}
VkResult VKAPI_CALL wait_lost(VkDevice, uint32_t, const VkFence*, VkBool32, uint64_t) { return VK_ERROR_DEVICE_LOST; }
VkResult VKAPI_CALL oom_then_signal(VkDevice, uint32_t, const VkFence*, VkBool32, uint64_t) {
    return ++wait_calls == 1 ? VK_ERROR_OUT_OF_HOST_MEMORY : VK_SUCCESS;
}
VkResult VKAPI_CALL fail_then_idle(VkDevice) { return ++wait_calls == 1 ? VK_ERROR_OUT_OF_HOST_MEMORY : VK_SUCCESS; }
VkResult VKAPI_CALL idle_lost(VkDevice) { ++wait_calls; return VK_ERROR_DEVICE_LOST; }
}

static void swapchain_wait_completion() {
    Registry r;
    FakeOps ops(0xD1);
    const uint64_t id = r.add(desc(0xA));
    const uint64_t serial = frame(r, ops, {id}, 0x4FA);
    r.release(id);
    fake::wait_calls = 0;
    CHECK(r.wait_fences(ops.dev, {handle<VkFence>(0x4FA)}, &fake::timeout_then_signal) == VK_TIMEOUT);
    // A timeout is neither completion nor permission to loop in present/recreate. Retain the reader and its view.
    CHECK(fake::wait_calls == 1 && !r.done(serial));
    r.collect(ops);
    CHECK(!r.gone(id) && !ops.views.empty());
    CHECK(r.wait_fences(ops.dev, {handle<VkFence>(0x4FA)}, &fake::timeout_then_signal) == VK_SUCCESS);
    CHECK(fake::wait_calls == 2 && fake::signalled.count(0x4FA) && r.done(serial));
    r.collect(ops);
    CHECK(r.gone(id) && ops.views.empty() && ops.sets.empty());
    // Device loss also ends the GPU's uses, without waiting forever for a signalled fence.
    const uint64_t lost = r.add(desc(0xB));
    const uint64_t lost_serial = frame(r, ops, {lost}, 0x4FB);
    r.wait_fences(ops.dev, {handle<VkFence>(0x4FB)}, &fake::wait_lost);
    CHECK(r.done(lost_serial));
    r.release(lost);
    r.collect(ops);
    CHECK(r.gone(lost) && ops.views.empty() && ops.sets.empty());
    fake::wait_calls = 0;
    CHECK(r.wait_device(ops.dev, &fake::fail_then_idle) == VK_ERROR_OUT_OF_HOST_MEMORY);
    CHECK(fake::wait_calls == 1);  // an allocation error must return to the failure boundary, never retry the device
    fake::wait_calls = 0;
    r.wait_device(ops.dev, &fake::idle_lost);
    CHECK(fake::wait_calls == 1);
    const auto pending = r.add(desc(0xC));
    const auto pending_serial = frame(r, ops, {pending}, 0x4FC);
    fake::wait_calls = 0;
    CHECK(r.wait_fences(ops.dev, {handle<VkFence>(0x4FC)}, &fake::oom_then_signal) == VK_ERROR_OUT_OF_HOST_MEMORY);
    r.stop_polling();
    CHECK(fake::wait_calls == 1 && !r.done(pending_serial)); // failed wait cannot complete or retry a submitted frame
    r.forget_device(&ops, ops.dev, "game device teardown");
    r.release(pending);
    CHECK(r.gone(pending) && ops.views.empty() && ops.sets.empty());
}

int main() {
    swapchain_wait_completion();
    register_and_draw();
    drain_before_release();
    polled_from_another_thread();
    failures_and_device();
    drop_and_device_loss();
    release_during_prepare();
    std::printf("vk_external_test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
