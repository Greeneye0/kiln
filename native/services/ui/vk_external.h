// SPDX-License-Identifier: MIT
// kiln.ui: images the overlay samples but does not own (kui::vk::register_external_image, since 0.2.0-dev.32.2 for
// kiln.preview's targets, kiln#167 step 3). The registry and its rules, pure for the host test (tests/vk_external_test.cpp,
// a fake Vulkan): the view and descriptor set Kiln makes for such an image, which overlay frame sampled it last, when
// that frame's submission completed, and when the view and set may go. vk.cpp drives it from the present hook and does
// the Vulkan calls through `Ops`; anyone may register, release and ask from any thread.
//
// Lifetime. An image is sampled only in the layout its owner promises (`layout`); the registry never changes a layout and
// never synchronizes the image's producer: the overlay's submit does (vk.cpp: a memory barrier against all earlier work
// on the queue and the present semaphores waited at the fragment stage). Its owner must keep the image alive until
// done(last_use(id)) after its last draw, then release(id), and may destroy the image once gone(id): the registry's view
// and set are destroyed by then (on the overlay's next present).
// Markers. Each overlay frame is a serial; a texture sampled in it gets that serial as its last use. A serial is done once
// the frame was built without a submit, or its submission's fence signalled (polled with vkGetFenceStatus, from any
// thread, under the registry's lock), or its fence was waited before reuse. Done is conservative: every earlier serial
// still in flight holds later ones back.
// Locks. One leaf mutex. Ops calls (the overlay thread, under vk.cpp's g_mu) happen outside it.
#pragma once
#ifndef VK_NO_PROTOTYPES
#define VK_NO_PROTOTYPES
#endif
#include <vulkan/vulkan.h>

#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <mutex>
#include <thread>
#include <unordered_map>
#include <vector>

#include "image_budget.h"

namespace kui::vkext {

// Descriptor sets the external textures may hold at once, inside image_budget.h's kReserved (the pool's reserve).
inline constexpr uint32_t kMaxExternal = kui::img::kExternalTextures;

enum class State : uint8_t {
    unknown = 0,  // no such texture (never registered, or released and gone)
    pending,      // registered; its view and set are made on the overlay's next frame
    ready,        // drawable
    failed,       // its view or set could not be made, or it is not on the overlay's device (why says which)
    dropped,      // the overlay dropped it (swapchain recreated, device gone, drawing off): register the image again
};

struct Desc {
    VkDevice device = VK_NULL_HANDLE;    // the image's device; VK_NULL_HANDLE = the overlay's (not checked)
    VkImage image = VK_NULL_HANDLE;
    VkImageView view = VK_NULL_HANDLE;   // a borrowed view, or VK_NULL_HANDLE: the registry makes one from view_info
    VkImageViewCreateInfo view_info{};   // used when view is null (its image is set to `image`)
    VkFormat format = VK_FORMAT_UNDEFINED;
    VkExtent2D extent{};
    VkImageLayout layout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
    // Counted in kMaxExternal. A render texture (render_texture.cpp, 0.2.0-dev.32.14) is not: its sets come out of
    // image_budget.h's kTextureSets.
    bool counted = true;
};

// The overlay device's calls (vk.cpp: the real ones with ImGui's Vulkan backend; the host test: fakes).
struct Ops {
    virtual ~Ops() = default;
    virtual VkDevice device() const = 0;
    virtual bool create_view(const VkImageViewCreateInfo& info, VkImageView* out) = 0;
    virtual void destroy_view(VkImageView view) = 0;
    virtual uint64_t add_texture(VkImageView view, VkImageLayout layout) = 0;  // a descriptor set; 0: none
    virtual void remove_texture(uint64_t set) = 0;
};

class Registry {
    struct Entry {
        Desc d;
        State state = State::pending;
        VkDevice made_on = VK_NULL_HANDLE;  // the device the view/set below belong to
        VkImageView view = VK_NULL_HANDLE;  // Kiln's own (destroyed by collect), or the borrowed one
        bool own_view = false;
        uint64_t set = 0;
        uint64_t last_use = 0;
        bool released = false, busy = false;  // busy: prepare/collect works on it outside the lock
        char why[112] = "";
    };
    struct Flight {
        uint64_t serial;
        VkDevice device;
        VkFence fence;                 // VK_NULL_HANDLE: unknown (a frame that faulted): until its device goes
        PFN_vkGetFenceStatus status;
    };
    mutable std::mutex mu_;
    std::unordered_map<uint64_t, Entry> entries_;
    std::vector<Flight> flights_;
    uint64_t next_ = 0, counter_ = 0, serial_ = 0, built_ = 0, generation_ = 0;
    VkDevice frame_device_ = VK_NULL_HANDLE;
    bool in_frame_ = false, sampled_ = false, tracks_images_ = false;

    static void say(char (&out)[112], const char* text) { std::snprintf(out, sizeof out, "%s", text ? text : ""); }
    static bool holds(const Entry& e) { return e.set || (e.own_view && e.view); }
    // mu_ held: complete the flights whose fences signalled (a lost device completes everything).
    void poll_locked() {
        for (auto it = flights_.begin(); it != flights_.end();) {
            const VkResult r = it->fence && it->status ? it->status(it->device, it->fence) : VK_NOT_READY;
            if (r == VK_SUCCESS || r == VK_ERROR_DEVICE_LOST) it = flights_.erase(it);
            else ++it;
        }
    }
    uint64_t low_locked() const {
        uint64_t low = built_;
        for (const Flight& f : flights_) low = std::min(low, f.serial - 1);
        return low;
    }

public:
    // ---- any thread ----
    // 0: refused (no image, a view of its own with no format, or kMaxExternal counted ones or kTextureSets render textures'
    // exist, released ones included until their view and set are gone).
    uint64_t add(const Desc& d) {
        if (!d.image || (!d.view && d.view_info.format == VK_FORMAT_UNDEFINED) || !d.extent.width || !d.extent.height) return 0;
        std::lock_guard lk(mu_);
        const auto alike = std::count_if(entries_.begin(), entries_.end(), [&](const auto& kv) { return kv.second.d.counted == d.counted; });
        if (alike >= static_cast<std::ptrdiff_t>(d.counted ? kMaxExternal : kui::img::kTextureSets)) return 0;
        Entry e;
        e.d = d;
        e.d.view_info.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO;
        e.d.view_info.image = d.image;
        const uint64_t id = ++next_;
        entries_.emplace(id, e);
        return id;
    }
    // Ends the texture: never drawn again. Its view and set go on the overlay's next present after the frames that
    // sampled it completed (gone(id) then). Idempotent.
    void release(uint64_t id) {
        std::lock_guard lk(mu_);
        auto it = entries_.find(id);
        if (it == entries_.end()) return;
        it->second.released = true;
        if (!holds(it->second) && !it->second.busy) entries_.erase(it);
    }
    State state(uint64_t id, char (*why)[112] = nullptr) const {
        std::lock_guard lk(mu_);
        const auto it = entries_.find(id);
        if (it == entries_.end() || it->second.released) return State::unknown;
        if (why) std::snprintf(*why, sizeof *why, "%s", it->second.why);
        return it->second.state;
    }
    bool gone(uint64_t id) const {
        std::lock_guard lk(mu_);
        return entries_.find(id) == entries_.end();
    }
    // The overlay submission marker of the last frame that sampled the texture (0: never sampled).
    uint64_t last_use(uint64_t id) const {
        std::lock_guard lk(mu_);
        const auto it = entries_.find(id);
        return it == entries_.end() ? 0 : it->second.last_use;
    }
    // Whether the overlay frame `marker` (and every earlier one) is complete. Polls the fences in flight.
    bool done(uint64_t marker) {
        if (!marker) return true;
        std::lock_guard lk(mu_);
        poll_locked();
        return marker <= low_locked();
    }
    bool idle(uint64_t id) {
        std::lock_guard lk(mu_);
        const auto it = entries_.find(id);
        if (it == entries_.end() || !it->second.last_use) return true;
        poll_locked();
        return it->second.last_use <= low_locked();
    }
    // Every live texture is dropped (not drawable; its owner registers the image again): the swapchain was recreated, the
    // overlay's drawing went off. Their views and sets go as released ones do.
    void drop_all(const char* why) {
        std::lock_guard lk(mu_);
        for (auto& [id, e] : entries_)
            if (!e.released && e.state != State::dropped) {
                e.state = State::dropped;
                say(e.why, why);
            }
        ++generation_;
    }
    uint64_t generation() const { std::lock_guard lk(mu_); return generation_; }
    size_t size() const { std::lock_guard lk(mu_); return entries_.size(); }
    // Work for the overlay: textures to make, or views and sets to destroy.
    bool work() const {
        std::lock_guard lk(mu_);
        for (const auto& [id, e] : entries_)
            if (e.state == State::pending || ((e.released || e.state != State::ready) && holds(e))) return true;
        return false;
    }

    // ---- the overlay thread (vk.cpp, g_mu held) ----
    // Makes the views and sets of the pending textures on this device. A texture of another device fails.
    void prepare(Ops& ops) {
        struct Job { uint64_t id; Desc d; };
        std::vector<Job> jobs;
        {
            std::lock_guard lk(mu_);
            for (auto& [id, e] : entries_)
                if (e.state == State::pending && !e.released && !e.busy) {
                    if (e.d.device && e.d.device != ops.device()) {
                        e.state = State::failed;
                        say(e.why, "the image is not on the device Kiln's overlay draws with");
                        continue;
                    }
                    e.busy = true;
                    jobs.push_back({id, e.d});
                }
        }
        for (const Job& j : jobs) {
            VkImageView view = j.d.view;
            const bool own = !view;
            const char* failure = nullptr;
            uint64_t set = 0;
            if (own && !ops.create_view(j.d.view_info, &view)) {
                view = VK_NULL_HANDLE;
                failure = "the overlay could not make a view of the image (vkCreateImageView failed)";
            }
            if (!failure && !(set = ops.add_texture(view, j.d.layout)))
                failure = "the overlay's descriptor pool gave the image no descriptor set";
            if (failure && own && view) { // never sampled: release a partial image without polling or waiting
                ops.destroy_view(view);
                view = VK_NULL_HANDLE;
            }
            std::lock_guard lk(mu_);
            auto it = entries_.find(j.id);
            if (it == entries_.end()) {  // never: busy entries stay; but nothing made may leak
                if (set) ops.remove_texture(set);
                if (own && view) ops.destroy_view(view);
                continue;
            }
            Entry& e = it->second;
            e.busy = false;
            e.made_on = ops.device();
            e.view = view;
            e.own_view = own;
            e.set = set;
            if (e.state != State::pending) continue;  // dropped meanwhile: collect destroys what was made
            if (failure) {
                e.state = State::failed;
                say(e.why, failure);
            } else {
                e.state = State::ready;
                e.why[0] = 0;
            }
        }
    }
    // Destroys the views and sets of released, dropped and failed textures once their last use is done (on this
    // device); released textures with nothing left are forgotten.
    void collect(Ops& ops) {
        struct Job { uint64_t id; VkImageView view; uint64_t set; };
        std::vector<Job> jobs;
        {
            std::lock_guard lk(mu_);
            poll_locked();
            const uint64_t low = low_locked();
            for (auto it = entries_.begin(); it != entries_.end();) {
                Entry& e = it->second;
                const bool ended = e.released || e.state != State::ready;
                if (ended && !e.busy && holds(e) && e.made_on == ops.device() && e.last_use <= low) {
                    e.busy = true;
                    jobs.push_back({it->first, e.own_view ? e.view : VK_NULL_HANDLE, e.set});
                } else if (e.released && !holds(e) && !e.busy) {
                    it = entries_.erase(it);
                    continue;
                }
                ++it;
            }
        }
        for (const Job& j : jobs) {
            if (j.set) ops.remove_texture(j.set);
            if (j.view) ops.destroy_view(j.view);
            std::lock_guard lk(mu_);
            auto it = entries_.find(j.id);
            if (it == entries_.end()) continue;
            Entry& e = it->second;
            e.busy = false;
            e.set = 0;
            e.view = VK_NULL_HANDLE;
            e.made_on = VK_NULL_HANDLE;
            if (e.released) entries_.erase(it);
        }
    }
    // A frame of the overlay begins on `device`: textures sampled until end_frame get its serial.
    uint64_t begin_frame(VkDevice device, img::FrameProgress* images = nullptr) {
        std::lock_guard lk(mu_);
        serial_ = ++counter_;
        frame_device_ = device;
        in_frame_ = true;
        sampled_ = false;
        // collect already polled the fences. Share one conservative snapshot
        // with the overlay's pixel images, without polling under their lock.
        tracks_images_ = images != nullptr;
        if (images) *images = {serial_, low_locked()};
        return serial_;
    }
    // Inside a frame: a ready texture's descriptor set (as ImGui's texture id), and the texture's last use is this frame.
    bool sample(uint64_t id, uint64_t* set) {
        std::lock_guard lk(mu_);
        const auto it = entries_.find(id);
        if (!in_frame_ || it == entries_.end()) return false;
        Entry& e = it->second;
        if (e.released || e.state != State::ready || !e.set || e.made_on != frame_device_) return false;
        e.last_use = serial_;
        sampled_ = true;
        if (set) *set = e.set;
        return true;
    }
    bool sampled() const { std::lock_guard lk(mu_); return in_frame_ && sampled_; }
    // The frame's commands were submitted with `fence`.
    void submitted(VkDevice device, VkFence fence, PFN_vkGetFenceStatus status) {
        std::lock_guard lk(mu_);
        if (in_frame_ && fence && status) flights_.push_back({serial_, device, fence, status});
    }
    // The frame is over (submitted or not). faulted: it may have reached the GPU unseen; held until its device goes.
    void end_frame(bool faulted) {
        std::lock_guard lk(mu_);
        if (!in_frame_) return;
        if (faulted && (sampled_ || tracks_images_)) flights_.push_back({serial_, frame_device_, VK_NULL_HANDLE, nullptr});
        built_ = serial_;
        in_frame_ = false;
        sampled_ = false;
    }
    // The overlay waited this fence (before reusing it, or before destroying it): its submission is complete.
    void fence_waited(VkFence fence) {
        std::lock_guard lk(mu_);
        flights_.erase(std::remove_if(flights_.begin(), flights_.end(), [&](const Flight& f) { return f.fence == fence; }),
                       flights_.end());
    }
    // A timeout is not completion; a negative result must return to the overlay's failure boundary, not call the
    // device again. Only success/device loss completes these fences. No registry lock is held over a driver wait.
    VkResult wait_fences(VkDevice device, const std::vector<VkFence>& fences, PFN_vkWaitForFences wait, uint64_t timeout = 100000000ull) {
        VkResult result = VK_SUCCESS;
        if (!fences.empty()) {
            result = wait(device, static_cast<uint32_t>(fences.size()), fences.data(), VK_TRUE, timeout);
            if (result != VK_SUCCESS && result != VK_ERROR_DEVICE_LOST) {
                if (result < 0) stop_polling();
                return result; // timeout leaves every completion marker and resource owned, not a retry loop
            }
        }
        for (auto f : fences) fence_waited(f);
        if (result < 0) stop_polling();
        return result;
    }
    VkResult wait_device(VkDevice device, PFN_vkDeviceWaitIdle wait) {
        const VkResult result = wait(device);
        if (result < 0) stop_polling();
        return result;
    }
    // Failure stops driver work, including completion polls from another thread. Unknown flights stay conservative
    // until the game's own teardown removes their fences/device; never query a failed device to free an image sooner.
    void stop_polling() {
        std::lock_guard lk(mu_);
        for (auto& f : flights_) f.status = nullptr;
    }
    // The device is idle and about to go (or ImGui's backend leaves it): every view and set made on it is destroyed now
    // (ops null: they go with the device), its flights are over, and its textures are dropped.
    void forget_device(Ops* ops, VkDevice device, const char* why) {
        struct Job { VkImageView view; uint64_t set; };
        std::vector<Job> jobs;
        {
            std::lock_guard lk(mu_);
            flights_.erase(std::remove_if(flights_.begin(), flights_.end(), [&](const Flight& f) { return f.device == device; }),
                           flights_.end());
            for (auto it = entries_.begin(); it != entries_.end();) {
                Entry& e = it->second;
                if (e.made_on == device || (e.d.device == device && !holds(e))) {
                    if (holds(e)) jobs.push_back({e.own_view ? e.view : VK_NULL_HANDLE, e.set});
                    e.set = 0;
                    e.view = VK_NULL_HANDLE;
                    e.made_on = VK_NULL_HANDLE;
                    if (e.released) {
                        it = entries_.erase(it);
                        continue;
                    }
                    if (e.state != State::dropped) {
                        e.state = State::dropped;
                        say(e.why, why);
                    }
                }
                ++it;
            }
            ++generation_;
        }
        if (ops)
            for (const Job& j : jobs) {
                if (j.set) ops->remove_texture(j.set);
                if (j.view) ops->destroy_view(j.view);
            }
    }
};

}  // namespace kui::vkext

// The bridge other parts of kiln.ui use (vk.cpp; one registry for the process). C++ only: no public ABI.
namespace kui::vk {
using ExternalTexture = uint64_t;  // 0: none

// An image the overlay may sample with the existing image-draw path (kiln.preview's targets; game art later). `image`
// must stay alive and in `expected` layout whenever a frame may sample it, until done(last_use(id)) after release.
// device: the image's VkDevice (VK_NULL_HANDLE: not checked); the texture fails if the overlay draws with another one.
ExternalTexture register_external_image(VkImage image, VkImageView view, VkFormat format, VkExtent2D extent,
                                        VkImageLayout expected = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                                        VkDevice device = VK_NULL_HANDLE);
ExternalTexture register_external_image(VkImage image, const VkImageViewCreateInfo& view, VkFormat format, VkExtent2D extent,
                                        VkImageLayout expected = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                                        VkDevice device = VK_NULL_HANDLE, bool counted = true);
void release_external(ExternalTexture id);
uint64_t last_use(ExternalTexture id);  // the overlay submission marker of the last frame that sampled it (0: never)
bool use_done(uint64_t marker);         // that submission (and every earlier one) completed or never reached the GPU
bool external_idle(ExternalTexture id); // use_done(last_use(id)), as one step
bool external_gone(ExternalTexture id); // released and its view and set destroyed (the image may go now)
vkext::State external_state(ExternalTexture id, char (*why)[112] = nullptr);
// Overlay thread, inside a frame only: the texture's descriptor set as ImGui's texture id (true), marking this frame
// its last use; false when it is not drawable.
bool external_sample(ExternalTexture id, uint64_t* tex_id);
uint64_t external_generation();         // moves when textures were dropped (swapchain recreated, device gone, drawing off)
// The overlay's Vulkan state for kiln.preview's capability: 0 not drawing yet, 1 drawing (ImGui's Vulkan backend is up
// on the game's device), 2 off for the session (why says why).
uint32_t overlay_vk_state(char (*why)[160] = nullptr);
VkDevice overlay_device();              // the device ImGui's Vulkan backend draws with (null before it started)
// Called (outside the overlay's locks) after overlay_vk_state changed. Up to eight listeners (kiln.preview, render
// textures, world faces, scene surfaces); setting one twice keeps one.
void set_overlay_listener(void (*fn)());
}  // namespace kui::vk
