// SPDX-License-Identifier: MIT
// Pure lifetime core. No game, GPU, OS or overlay dependencies. All public operations are serialized; only drain,
// produce_all and tick invoke the backend. Their caller must supply the verified main-loop stage (step 2c: the game's
// own frame recording, RecordHook), never a UI/render callback.
#pragma once
#include <cmath>
#include <cstdio>
#include <mutex>
#include <unordered_map>
#include <unordered_set>
#include <vector>
#include "services/kiln_preview.h"

namespace kpreview {
inline constexpr const char* kNoBackend = "the character preview backend is not in this build yet";
// A backend attached without advertising (status.installed 0): it renders, nothing draws its targets.
inline constexpr const char* kNotDrawn = "the character preview renders into Kiln's own targets but cannot be drawn yet";
// Step 3: the overlay dropped the textures it sampled (the game's swapchain was recreated): drawn again from the next frame.
inline constexpr const char* kRedrawn = "the overlay's swapchain was recreated; the preview is drawn again from its next frame";

// An engine image reference (16 bytes: owner, index/flags). Native-internal only; never crosses an ABI.
struct ImageRef {
    uint64_t lo = 0, hi = 0;
};
// A target the backend successfully produced: its frame slot, the live width/height/format the engine reports, the
// engine reference and (step 3) the overlay's external texture of it (kui::vk), the one kiln.ui's image draws sample.
struct PublishedTarget {
    uint64_t frame = 0;
    uint32_t slot = 0, width = 0, height = 0, format = 0;
    ImageRef ref;
    uint64_t texture = 0;
};

struct ProducedFrame {
    uint32_t state = KILN_PREVIEW_WAITING; // WAITING, READY or FAILED
    uint64_t fence = 0;                  // this frame's use of a target (0: none); instance retirement waits for it
    const char* detail = "";             // copied before returning from produce_all
    bool skipped = false;                // nothing recorded (e.g. the next slot is still in flight): state unchanged
    bool published = false;              // record is a successfully produced target
    bool fatal = false;                  // a fault: the backend turned itself off for the session
    PublishedTarget record;
};
struct Retiring {
    uint64_t resource, fence;
};

// An instance owns its engine preview and targets. Creation failure leaves out=0. set_size may come at any time (it
// starts new targets; the old ones are handed back in `retire` with their own fences, released by release_target
// once retire_done). destroy_instance comes after the instance's last fence and releases what it still holds; false
// means "not possible this frame, ask again" (the resource stays queued). Backend lifetime exceeds Core's. No implicit
// destructor calls: they would run on an arbitrary thread and could free in-flight work.
struct PreviewBackend {
    virtual ~PreviewBackend() = default;
    virtual KilnResult create_instance(uint32_t width, uint32_t height, uint64_t session, uint32_t player, uint64_t& out) = 0;
    virtual bool destroy_instance(uint64_t instance) = 0;
    virtual KilnResult set_size(uint64_t instance, uint32_t width, uint32_t height, std::vector<Retiring>& retire) = 0;
    virtual KilnResult set_rotation(uint64_t instance, float radians) = 0;
    virtual ProducedFrame produce(uint64_t instance, uint64_t frame) = 0;
    virtual bool release_target(uint64_t target) = 0;
    virtual bool retire_done(uint64_t fence) = 0;
};

class Core {
    struct Entry {
        KilnOwner owner = 0;
        KilnPreviewInfo info{};
        KilnHandle image = 0;
        uint64_t instance = 0, fence = 0;
        uint32_t applied_width = 0, applied_height = 0;
        float rotation = 0.0f;
        bool live = true, has_published = false, rotation_dirty = false;
        PublishedTarget published;
    };
    struct Retired { uint64_t resource, fence; bool target; };
    mutable std::mutex mu_;
    PreviewBackend* backend_;
    bool advertise_ = true, disabled_ = false;
    char disabled_detail_[128] = {};
    std::vector<Retiring> retiring_;
    std::unordered_map<KilnHandle, Entry> entries_;
    std::unordered_map<KilnOwner, std::vector<KilnHandle>> owners_;
    std::unordered_set<KilnOwner> revoked_;
    std::vector<Retired> retired_;
    KilnHandle next_ = 0;
    uint64_t publish_gen_ = 1;  // moves whenever any handle's drawn texture may have changed
    uint64_t session_ = 0, world_ = 0;
    uint32_t player_ = 0, live_ = 0;

    static void detail(char (&out)[128], const char* text) { std::snprintf(out, sizeof out, "%s", text ? text : ""); }
    void retire_instance(Entry& e) {
        if (!e.instance) return;
        retired_.push_back({e.instance, e.fence, false});
        e.instance = 0;
        e.fence = 0;
        e.rotation_dirty = true; // a returning subject gets a new instance with the requested yaw
    }
    void end(Entry& e, uint32_t state, uint32_t reason, const char* text) {
        if (!e.live) return;
        e.live = false;
        --live_;
        e.info.state = state; e.info.reason = reason;
        detail(e.info.detail, text);
        retire_instance(e);
        e.has_published = false; e.published = {};
        ++publish_gen_;
    }
public:
    explicit Core(PreviewBackend* backend = nullptr, bool advertise = true) : backend_(backend), advertise_(advertise) {}
    static bool valid_size(uint32_t w, uint32_t h) { return w >= 1 && w <= 4096 && h >= 1 && h <= 4096; }
    bool installed() const { std::lock_guard lock(mu_); return backend_ != nullptr; }
    uint32_t demand() const { std::lock_guard lock(mu_); return live_; }
    // Work for the main-loop stage: live handles, or queued instances/targets still to retire.
    bool busy() const { std::lock_guard lock(mu_); return live_ || !retired_.empty(); }
    void counts(uint32_t* waiting, uint32_t* ready) const {
        std::lock_guard lock(mu_);
        uint32_t w = 0, r = 0;
        for (const auto& [_, e] : entries_) {
            if (e.info.state == KILN_PREVIEW_WAITING) ++w;
            else if (e.info.state == KILN_PREVIEW_READY) ++r;
        }
        if (waiting) *waiting = w;
        if (ready) *ready = r;
    }
    // Install the backend once, before any handle exists (kiln-ui's on_ready). advertise=false keeps status.installed
    // (the ui.character_preview capability) at 0 while the backend renders nothing anyone can draw.
    bool attach(PreviewBackend* backend, bool advertise) {
        std::lock_guard lock(mu_);
        if (backend_ || !entries_.empty() || !backend) return false;
        backend_ = backend; advertise_ = advertise;
        return true;
    }
    // A fault turned the backend off for the session: every live handle FAILS with `text`, later creates fail at once.
    // Queued retirement continues (the backend decides what it may still release).
    void disable(const char* text) {
        std::lock_guard lock(mu_);
        disabled_ = true;
        detail(disabled_detail_, text);
        for (auto& [h, e] : entries_) end(e, KILN_PREVIEW_FAILED, KILN_PREVIEW_BACKEND_FAILED, disabled_detail_);
    }
    bool disabled() const { std::lock_guard lock(mu_); return disabled_; }
    bool disabled_why(char (&out)[128]) const {
        std::lock_guard lock(mu_);
        if (disabled_) std::snprintf(out, sizeof out, "%s", disabled_detail_);
        return disabled_;
    }
    // Ends every live handle (the client's shutdown); their instances and targets queue for retirement.
    void end_all(uint32_t state, uint32_t reason, const char* text) {
        std::lock_guard lock(mu_);
        for (auto& [h, e] : entries_) end(e, state, reason, text);
    }
    KilnResult published(KilnHandle h, PublishedTarget* out) const {
        if (!out) return KILN_ERR_INVALID_ARGUMENT;
        *out = {};
        std::lock_guard lock(mu_);
        const auto it = entries_.find(h);
        if (it == entries_.end()) return KILN_ERR_NOT_FOUND;
        if (!it->second.live || !it->second.has_published) return KILN_ERR_UNAVAILABLE;
        *out = it->second.published;
        return KILN_OK;
    }
    size_t retiring() const { std::lock_guard lock(mu_); return retired_.size(); }
    // What kiln.ui's image draws sample: each live handle's image with its newest published texture. The generation
    // moves whenever that may have changed (the glue rebuilds its draw table then).
    uint64_t publish_generation() const { std::lock_guard lock(mu_); return publish_gen_; }
    std::vector<std::pair<KilnHandle, uint64_t>> drawn() const {
        std::lock_guard lock(mu_);
        std::vector<std::pair<KilnHandle, uint64_t>> out;
        for (const auto& [h, e] : entries_)
            if (e.live && e.has_published && e.image && e.published.texture) out.push_back({e.image, e.published.texture});
        return out;
    }
    // The overlay dropped its textures: every READY handle waits (draws nothing) until its next published frame.
    void wait_all(const char* text) {
        std::lock_guard lock(mu_);
        for (auto& [h, e] : entries_)
            if (e.live && e.has_published) {
                e.has_published = false; e.published = {};
                e.info.state = KILN_PREVIEW_WAITING;
                detail(e.info.detail, text);
            }
        ++publish_gen_;
    }

    // world is an incarnation token, not a pointer. A changed binding ends *all* old handles, even unavailable ones.
    // An empty binding cannot later acquire a player on behalf of an old request.
    void bind(uint64_t session, uint32_t player, uint64_t world) {
        std::lock_guard lock(mu_);
        if (session_ == session && player_ == player && world_ == world) return;
        for (auto& [h, e] : entries_) end(e, KILN_PREVIEW_ENDED, KILN_PREVIEW_BINDING_CHANGED, "the client session, world or local player changed");
        session_ = session; player_ = player; world_ = world;
    }
    KilnResult create(KilnOwner owner, uint32_t w, uint32_t h, KilnHandle* out, KilnHandle image = 0) {
        if (!out) return KILN_ERR_INVALID_ARGUMENT;
        *out = 0;
        if (!valid_size(w, h)) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(mu_);
        if (revoked_.count(owner)) return KILN_ERR_REVOKED;
        Entry e;
        e.owner = owner; e.image = image;
        e.info.size = sizeof e.info;
        e.info.state = backend_ ? KILN_PREVIEW_WAITING : KILN_PREVIEW_UNAVAILABLE;
        e.info.reason = backend_ ? KILN_PREVIEW_NONE : KILN_PREVIEW_NO_BACKEND;
        e.info.width = w; e.info.height = h; e.info.session = session_; e.info.player = player_;
        detail(e.info.detail, backend_ ? "" : kNoBackend);
        if (disabled_) {  // terminal at once: the session's backend is off
            e.live = false;
            e.info.state = KILN_PREVIEW_FAILED; e.info.reason = KILN_PREVIEW_BACKEND_FAILED;
            detail(e.info.detail, disabled_detail_);
        }
        const KilnHandle handle = ++next_;
        entries_.emplace(handle, e);
        owners_[owner].push_back(handle);
        if (e.live) ++live_;
        *out = handle;
        return KILN_OK;
    }
    KilnResult info(KilnHandle h, KilnPreviewInfo* out) const {
        if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(mu_);
        const auto it = entries_.find(h);
        if (it == entries_.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second.info;
        return KILN_OK;
    }
    KilnResult resize(KilnHandle h, uint32_t w, uint32_t height) {
        if (!valid_size(w, height)) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(mu_);
        const auto it = entries_.find(h);
        if (it == entries_.end()) return KILN_ERR_NOT_FOUND;
        auto& e = it->second;
        if (!e.live) return KILN_ERR_UNAVAILABLE;
        e.info.width = w; e.info.height = height;
        return KILN_OK;
    }
    KilnResult set_rotation(KilnHandle h, float radians) {
        if (!std::isfinite(radians)) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(mu_);
        const auto it = entries_.find(h);
        if (it == entries_.end()) return KILN_ERR_NOT_FOUND;
        auto& e = it->second;
        if (!e.live) return KILN_ERR_UNAVAILABLE;
        e.rotation = radians;
        e.rotation_dirty = true;
        return KILN_OK;
    }
    KilnResult image(KilnHandle h, KilnHandle* out) const {
        if (!out) return KILN_ERR_INVALID_ARGUMENT;
        *out = 0;
        std::lock_guard lock(mu_);
        const auto it = entries_.find(h);
        if (it == entries_.end()) return KILN_ERR_NOT_FOUND;
        if (it->second.live) *out = it->second.image;
        return KILN_OK;
    }
    KilnResult release(KilnHandle h, KilnHandle* freed_image = nullptr) {
        if (freed_image) *freed_image = 0;
        std::lock_guard lock(mu_);
        const auto it = entries_.find(h);
        if (it == entries_.end()) return KILN_OK;
        auto& e = it->second;
        end(e, KILN_PREVIEW_ENDED, KILN_PREVIEW_RELEASED, "the preview was released");
        // Explicit release also makes an already failed/ended record report ENDED.
        e.info.state = KILN_PREVIEW_ENDED; e.info.reason = KILN_PREVIEW_RELEASED;
        detail(e.info.detail, "the preview was released");
        if (freed_image) *freed_image = e.image;
        e.image = 0;
        return KILN_OK;
    }
    std::vector<KilnHandle> revoke_owner(KilnOwner owner) {
        std::lock_guard lock(mu_);
        revoked_.insert(owner);
        std::vector<KilnHandle> images;
        auto it = owners_.find(owner);
        if (it == owners_.end()) return images;
        for (const auto h : it->second) {
            auto& e = entries_.at(h);
            end(e, KILN_PREVIEW_ENDED, KILN_PREVIEW_OWNER_REVOKED, "the preview owner was revoked");
            if (e.image) images.push_back(e.image);
            entries_.erase(h);
        }
        owners_.erase(it);
        return images;
    }
    KilnResult status(KilnPreviewStatus* out) const {
        if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(mu_);
        *out = {};
        const bool shown = backend_ && advertise_;
        out->size = sizeof *out; out->installed = shown ? 1 : 0; out->live_handles = live_;
        // installed is what this build has (static); a fault this session shows in the detail (and in kiln.caps)
        detail(out->detail, disabled_ ? disabled_detail_ : shown ? "" : backend_ ? kNotDrawn : kNoBackend);
        return KILN_OK;
    }
    // Retire what is no longer in flight: instances (their engine preview and remaining targets) and targets a resize
    // replaced. Zero demand still drains; once drained, no backend call at all.
    void drain() {
        std::lock_guard lock(mu_);
        if (!backend_) return;
        for (auto it = retired_.begin(); it != retired_.end();) {
            if ((!it->fence || backend_->retire_done(it->fence)) &&
                (it->target ? backend_->release_target(it->resource) : backend_->destroy_instance(it->resource))) {
                it = retired_.erase(it);
            } else ++it;
        }
    }
    bool bound() const { std::lock_guard lock(mu_); return session_ && player_; }
    bool is_revoked(KilnOwner owner) const { std::lock_guard lock(mu_); return revoked_.count(owner) != 0; }
    bool is_live(KilnHandle h) const {
        std::lock_guard lock(mu_);
        const auto it = entries_.find(h);
        return it != entries_.end() && it->second.live;
    }
    enum class Source { Ready, Recreate, Waiting, Missing, Incompatible, Ended, Skip };
    using SelectInputs = Source (*)(KilnHandle, void*);
    // One recording stage: create missing instances, apply the newest size (new targets; the old ones queue with their
    // fences), produce. A skipped frame changes nothing; READY stays until a resize or the end of the handle.
    void produce_all(uint64_t frame, SelectInputs select = nullptr, void* context = nullptr) {
        std::lock_guard lock(mu_);
        if (!backend_ || !live_ || disabled_) return;
        for (auto& [h, e] : entries_) {
            if (!e.live || !e.info.session || !e.info.player) continue;
            if (select) {
                const auto source = select(h, context);
                if (source == Source::Skip) continue;
                if (source == Source::Recreate && e.instance) {
                    retire_instance(e);
                    e.has_published = false; e.published = {};
                    ++publish_gen_;
                    e.info.state = KILN_PREVIEW_WAITING;
                }
                if (source == Source::Ended) {
                    end(e, KILN_PREVIEW_ENDED, KILN_PREVIEW_BINDING_CHANGED, "the preview entity disappeared or changed");
                    continue;
                }
                if (source == Source::Incompatible) {
                    end(e, KILN_PREVIEW_FAILED, KILN_PREVIEW_BACKEND_FAILED,
                        "the character's equipment uses a skeleton incompatible with the preview");
                    continue;
                }
                if (source == Source::Waiting || source == Source::Missing) {
                    // A streamed-out actor can remain alive indefinitely. Release its models and render
                    // targets after their last use. A transient ECS read failure only hides the picture.
                    if (source == Source::Missing) retire_instance(e);
                    if (e.has_published) { e.has_published = false; e.published = {}; ++publish_gen_; }
                    e.info.state = KILN_PREVIEW_WAITING;
                    detail(e.info.detail, source == Source::Missing ? "waiting for the client's equipped character model"
                                                                   : "waiting to verify the client character");
                    continue;
                }
            }
            if (!e.instance) {
                const KilnResult made = backend_->create_instance(e.info.width, e.info.height, e.info.session, e.info.player, e.instance);
                if (made == KILN_ERR_BUFFER_TOO_SMALL) {
                    e.instance = 0;
                    e.info.state = KILN_PREVIEW_WAITING;
                    e.info.reason = KILN_PREVIEW_NONE;
                    detail(e.info.detail, "too many character previews are active at once; waiting for a scene slot to free");
                    continue;
                }
                if (made != KILN_OK || !e.instance) {
                    e.instance = 0;
                    end(e, KILN_PREVIEW_FAILED, KILN_PREVIEW_BACKEND_FAILED, "the character preview instance could not be created");
                    if (made == KILN_ERR_INTERNAL) break;  // a fault: the caller turns the backend off for the rest
                    continue;
                }
                e.applied_width = e.info.width; e.applied_height = e.info.height;
            }
            if (e.applied_width != e.info.width || e.applied_height != e.info.height) {
                retiring_.clear();
                const KilnResult rc = backend_->set_size(e.instance, e.info.width, e.info.height, retiring_);
                for (const auto& r : retiring_) retired_.push_back({r.resource, r.fence, true});
                if (rc != KILN_OK) {
                    end(e, KILN_PREVIEW_FAILED, KILN_PREVIEW_BACKEND_FAILED, "the character preview could not be resized");
                    continue;
                }
                e.applied_width = e.info.width; e.applied_height = e.info.height;
                e.has_published = false; e.published = {};
                ++publish_gen_;
                e.info.state = KILN_PREVIEW_WAITING;  // the old picture retires; never shown as the new size
            }
            if (e.rotation_dirty) {
                if (backend_->set_rotation(e.instance, e.rotation) != KILN_OK) {
                    end(e, KILN_PREVIEW_FAILED, KILN_PREVIEW_BACKEND_FAILED, "the character preview rotation could not be set");
                    continue;
                }
                e.rotation_dirty = false;
            }
            const auto produced = backend_->produce(e.instance, frame);
            if (produced.fence > e.fence) e.fence = produced.fence;
            if (produced.state == KILN_PREVIEW_FAILED) {
                end(e, KILN_PREVIEW_FAILED, KILN_PREVIEW_BACKEND_FAILED,
                    produced.detail && *produced.detail ? produced.detail : "the character preview backend failed");
                if (produced.fatal) break;  // the caller's disable() ends the rest with the same reason
            } else if (!produced.skipped) {
                e.info.reason = KILN_PREVIEW_NONE;
                detail(e.info.detail, produced.detail);
                if (produced.published) {
                    if (!e.has_published || e.published.texture != produced.record.texture) ++publish_gen_;
                    e.published = produced.record;
                    e.published.frame = frame;
                    e.has_published = true;
                    e.info.state = KILN_PREVIEW_READY;
                    e.info.frame = frame;
                } else if (!e.has_published) {
                    e.info.state = KILN_PREVIEW_WAITING;
                }
            }
        }
    }
    void tick(uint64_t frame) {
        drain();
        produce_all(frame);
    }
};
} // namespace kpreview
