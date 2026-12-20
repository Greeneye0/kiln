// SPDX-License-Identifier: MIT
// kiln.ui's image registry: every overlay image's record and its texture's life. style.cpp keeps one over ImGui's texture
// list (image_registry_imgui.h); tests/image_registry_test.cpp and tests/game_art_cache_test.cpp run it over a fake GPU
// (tests/fake_image_backend.h), tests/style_image_test.cpp through style.cpp on a headless ImGui context.
//
//  - Admission (image_budget.h): images holding or waiting for a texture, plus freed or parking ones whose texture the
//    backend has not destroyed yet, stay under the budget (kMaxImages: the descriptor pool's share for Kiln's images). A
//    parked image holds no texture and no slot.
//  - Uploads: pixels wait in arrival order. Deferred uploads and device recreation share kUploadsPerFrame with new ones.
//  - What other threads see: the backend changes a texture's status and id while it records a frame (on the render
//    thread, under vk.cpp's lock; also when the device goes). Only frame_begin, the same thread before the frame, reads
//    them. It publishes each image's state, and every other call (image_state from any thread, the draws) reads only that.
//  - Freed images: the texture goes the backend's way (destroyed once no frame in flight uses it), then the record.
//  - Reloadable images (image_registry.h): an idle one can be parked: its texture goes as a freed image's does while its
//    record (handle, size, opaque bounds, pixel digest) stays. Drawn or asked about while parked it draws nothing and its
//    owner is told. A refill must have the same size and digest. An upload without a descriptor set can be parked too.
//  - Per-frame work follows the images holding textures, the uploads waiting and the freed ones dying: never the parked
//    records, however many a session keeps.
//  - Under the lock only map insertion and the render thread's texture creation and registration can allocate.
#pragma once
#include <cstddef>
#include <cstdint>
#include <mutex>
#include <new>
#include <unordered_map>
#include <utility>
#include <vector>

#include "image_budget.h"
#include "image_rect.h"
#include "image_registry.h"

namespace kui::imgreg {

enum class Kind : uint8_t {
    pixels,   // image_load / image_load_rgba: pixels uploaded into a texture of its own
    preview,  // kiln.preview's record: draws a published target, no texture of its own, not admitted (as before)
    texture,  // kiln.render's render texture record: draws its newest capture, no texture of its own, admitted
};
// A texture's backend status (Gpu::state; read only by frame_begin)
enum class TexState : uint8_t { pending, want_create, ready, no_set, destroyed };

// Gpu: using Tex; Tex* create(const std::vector<uint8_t>& rgba, int w, int h) (registered, to be uploaded);
// TexState state(const Tex*); void allow_create(Tex*, bool) (offer a pending creation to this frame's backend pass);
// void retire(Tex*) (destroy once no frame uses it; idempotent); void release(Tex*) (after
// destroyed: unregister and delete). All called under the registry's lock, by frame_begin only.
template <class Gpu>
class Registry {
public:
    using Tex = typename Gpu::Tex;

    struct Draw {
        bool found = false;
        Kind kind = Kind::pixels;
        int w = 0, h = 0;
        img::Rect opaque{};
        Tex* tex = nullptr;   // pixels: the texture to draw now (null: its place only)
        Wake wake = nullptr;  // tell the owner: wake(handle), after the call returns (outside the lock)
    };
    struct Asked {
        int32_t state = img::kUnknown;
        Wake wake = nullptr;
    };
    struct FrameNote {
        bool no_set = false;   // an upload got no descriptor set this frame
        size_t uploads = 0;    // textures created this frame
        size_t released = 0;   // textures destroyed by the backend and dropped this frame
    };

    explicit Registry(size_t budget = img::kMaxImages, Gpu gpu = Gpu()) : budget_(budget), gpu_(std::move(gpu)) {}
    // Records only: a texture belongs to the GPU side's own lifetime (ImGui's context). style.cpp never destroys its one.
    ~Registry() {
        for (auto& kv : images_) delete kv.second;
        for (Image* d = dead_; d;) {
            Image* n = d->dead_next;
            delete d;
            d = n;
        }
    }
    Registry(const Registry&) = delete;
    Registry& operator=(const Registry&) = delete;

    // Whether one more image would be admitted now (image_load asks before decoding a PNG).
    bool room() const {
        std::lock_guard lk(mu_);
        return room_locked();
    }

    // A pixel image: rgba (w * h * 4 bytes) is moved in. wake: reloadable, dg its pixels' digest. 0: refused (*full: the
    // overlay's images are full; else out of memory).
    KilnHandle add_pixels(KilnOwner owner, KilnHandle handle, std::vector<uint8_t>&& rgba, int w, int h, const img::Rect& opaque,
                          Wake wake, uint64_t dg, uint64_t now, bool* full = nullptr) noexcept {
        if (full) *full = false;
        Image* i = new (std::nothrow) Image;
        if (!i) return 0;
        i->handle = handle;
        i->owner = owner;
        i->kind = Kind::pixels;
        i->w = w, i->h = h;
        i->opaque = opaque;
        i->rgba = std::move(rgba);
        i->wake = wake;
        i->digest = dg;
        std::lock_guard lk(mu_);
        i->used_ms = now;
        i->used_frame = frame_;
        if (!room_locked()) {
            if (full) *full = true;
            delete i;
            return 0;
        }
        if (!insert_locked(i)) return 0;
        push_up(i);
        return handle;
    }

    // A record with no pixels of its own: a preview (never refused) or a render texture (admitted like an image).
    KilnHandle add_record(KilnOwner owner, KilnHandle handle, int w, int h, Kind kind, bool* full = nullptr) noexcept {
        if (full) *full = false;
        Image* i = new (std::nothrow) Image;
        if (!i) return 0;
        i->handle = handle;
        i->owner = owner;
        i->kind = kind;
        i->w = w, i->h = h;
        if (kind == Kind::texture) i->opaque = {0, 0, w, h};  // all of it (a capture's alpha is 1)
        std::lock_guard lk(mu_);
        if (kind == Kind::texture && !room_locked()) {
            if (full) *full = true;
            delete i;
            return 0;
        }
        return insert_locked(i) ? handle : 0;
    }

    void resize_preview(KilnHandle h, int w, int height) noexcept {
        std::lock_guard lk(mu_);
        if (Image* i = find_locked(h); i && i->kind == Kind::preview) i->w = w, i->h = height;
    }

    // image_free: the record goes now; a texture it holds goes the backend's way first (frame_begin). Never allocates.
    void free(KilnHandle h) noexcept {
        std::lock_guard lk(mu_);
        const auto it = images_.find(h);
        if (it == images_.end()) return;
        Image* i = it->second;
        images_.erase(it);
        if (i->in_up) unlink_up(i);
        if (i->res == Residency::parked) --parked_;
        std::vector<uint8_t>().swap(i->rgba);
        if (!i->tex) {  // nothing on the GPU to drain
            delete i;
            return;
        }
        if (i->in_tx) unlink_tx(i);
        i->dead_next = dead_;
        dead_ = i;
        ++dying_;
    }

    // A draw: counts as a use. The texture only when drawable now (uploaded with its descriptor set, not parked).
    Draw draw(KilnHandle h, uint64_t now) noexcept {
        Draw d;
        std::lock_guard lk(mu_);
        Image* i = find_locked(h);
        if (!i) return d;
        d.found = true;
        d.kind = i->kind;
        d.w = i->w, d.h = i->h;
        d.opaque = i->opaque;
        if (i->kind != Kind::pixels) return d;
        d.wake = use_locked(i, now);
        if (drawable_locked(i)) {
            i->last_draw = serial_;
            d.tex = i->tex;
        }
        return d;
    }

    // image_state: the published state (a parked image is waiting); counts as a use.
    Asked state(KilnHandle h, uint64_t now) noexcept {
        Asked a;
        std::lock_guard lk(mu_);
        Image* i = find_locked(h);
        if (!i) return a;
        if (i->kind == Kind::pixels) a.wake = use_locked(i, now);
        a.state = shown_locked(i);
        return a;
    }

    Peek peek(KilnHandle h) const noexcept {
        Peek p;
        std::lock_guard lk(mu_);
        const Image* i = find_locked(h);
        if (!i) return p;
        p.residency = i->res;
        p.state = shown_locked(i);
        p.reloadable = i->wake != nullptr;
        p.digest = i->digest;
        return p;
    }

    bool size(KilnHandle h, uint32_t* w, uint32_t* hgt) const noexcept {
        std::lock_guard lk(mu_);
        const Image* i = find_locked(h);
        if (!i) return false;
        if (w) *w = static_cast<uint32_t>(i->w);
        if (hgt) *hgt = static_cast<uint32_t>(i->h);
        return true;
    }

    bool opaque_rect(KilnHandle h, img::Rect* out) const noexcept {
        std::lock_guard lk(mu_);
        const Image* i = find_locked(h);
        if (!i) return false;
        *out = i->opaque;
        return true;
    }

    bool has_idle(KilnOwner owner, uint64_t now) const noexcept {
        std::lock_guard lk(mu_);
        return idle_locked(owner, now) != nullptr;
    }

    // An idle reloadable image of `owner` (failed first, then oldest use): parked (0: none). Its texture is
    // retired by frame_begin once its last draw completes. It draws nothing until refilled.
    KilnHandle park_idle(KilnOwner owner, uint64_t now) noexcept {
        std::lock_guard lk(mu_);
        Image* best = idle_locked(owner, now);
        if (!best) return 0;
        start_parking_locked(best);
        return best->handle;
    }

    // A reloadable image whose upload got no descriptor set: its texture is retired and it is parked (refill later).
    bool park_failed(KilnHandle h) noexcept {
        std::lock_guard lk(mu_);
        Image* i = find_locked(h);
        if (!i || !i->wake || i->res != Residency::resident || !i->failed || !i->tex || i->tex_dying) return false;
        start_parking_locked(i);
        return true;
    }

    // The same pixels for a parked (or parking) reloadable image.
    Refill refill(KilnHandle h, std::vector<uint8_t>&& rgba, int w, int hgt, uint64_t dg, uint64_t now) noexcept {
        std::lock_guard lk(mu_);
        Image* i = find_locked(h);
        if (!i) return Refill::unknown;
        if (i->kind != Kind::pixels || !i->wake) return Refill::unsupported;
        if (w != i->w || hgt != i->h || dg != i->digest || rgba.size() != static_cast<size_t>(w) * hgt * 4) return Refill::mismatch;
        switch (i->res) {
            case Residency::resident:
                return Refill::ok;  // already (a race between two wakes): nothing to do
            case Residency::parking:
                if (i->retire && !i->failed) {  // an idle texture still has its descriptor: keep it
                    i->retire = false;
                    i->res = Residency::resident;
                    i->shown = img::kWaiting;  // republished at the next frame_begin
                    break;
                }
                // A failed upload needs a new texture even before retirement begins.
                // Keep the old slot until destruction, then upload the new pixels.
                i->failed = false;
                i->rgba = std::move(rgba);
                i->res = Residency::resident;
                push_up(i);
                break;
            case Residency::parked:
                if (!room_locked()) return Refill::room;
                i->failed = false;
                i->rgba = std::move(rgba);
                i->res = Residency::resident;
                --parked_;
                push_up(i);
                break;
            default:
                return Refill::unknown;
        }
        i->used_ms = now > i->used_ms ? now : i->used_ms;
        i->used_frame = frame_;
        i->woke = false;
        ++refills_;
        return Refill::ok;
    }

    // The render thread, before the frame (under vk.cpp's lock, where the backend changes textures): freed and parked
    // textures go once destroyed, states are published, new textures are created (at most kUploadsPerFrame).
    void frame_begin(FrameNote* note = nullptr, img::FrameProgress progress = {}) noexcept {
        FrameNote n;
        std::lock_guard lk(mu_);
        ++frame_;
        // Empty frames advance ImGui's UnusedFrames even if the last draw's
        // fence hasn't signalled. Start backend retirement only after that draw
        // completes. The backend still guards its own asynchronous uploads.
        serial_ = progress.serial;
        for (Image** link = &dead_; Image* d = *link;) {
            if (gpu_.state(d->tex) == TexState::destroyed) {
                gpu_.release(d->tex);
                *link = d->dead_next;
                delete d;
                --dying_;
                ++n.released;
                continue;
            }
            if (d->last_draw <= progress.completed) gpu_.retire(d->tex);
            link = &d->dead_next;
        }
        size_t remaining = img::kUploadsPerFrame;
        for (Image* i = tx_.head; i;) {
            Image* next = i->tx_next;
            if (i->retire) {
                if (i->last_draw <= progress.completed) {
                    i->retire = false;
                    i->tex_dying = true;
                    gpu_.retire(i->tex);
                }
            } else if (i->tex_dying) {
                if (gpu_.state(i->tex) == TexState::destroyed) {
                    gpu_.release(i->tex);
                    i->tex = nullptr;
                    i->tex_dying = false;
                    unlink_tx(i);
                    ++n.released;
                    if (i->res == Residency::parking) {
                        i->res = Residency::parked;
                        ++parked_;
                    }  // else refilled meanwhile: its pixels upload below
                }
            } else {
                const TexState s = gpu_.state(i->tex);
                // A skipped recording pass or a full upload ring leaves previous
                // requests pending. Device teardown can put every live image
                // back in that state. Offer the oldest ones first, then new work.
                if (s == TexState::want_create) {
                    gpu_.allow_create(i->tex, remaining != 0);
                    if (remaining) --remaining;
                }
                if (s == TexState::no_set && !i->failed) {
                    i->failed = true;
                    n.no_set = true;
                }
                i->shown = img::state_of(i->failed, true, s == TexState::ready || s == TexState::no_set, s == TexState::ready);
            }
            i = next;
        }
        for (Image* i = up_.head; i && n.uploads < remaining;) {
            Image* next = i->up_next;
            if (!i->tex) {  // else its old texture is still being destroyed
                Tex* t = nullptr;
                try {
                    t = gpu_.create(i->rgba, i->w, i->h);
                } catch (...) {  // out of memory: the next frames try again
                    break;
                }
                if (!t) break;
                i->tex = t;
                i->failed = false;
                i->shown = img::kWaiting;
                unlink_up(i);
                std::vector<uint8_t>().swap(i->rgba);
                push_tx(i);
                ++n.uploads;
                ++uploads_;
            }
            i = next;
        }
        if (note) *note = n;
    }

    Stats stats() const noexcept {
        Stats s;
        std::lock_guard lk(mu_);
        s.live = images_.size();
        s.parked = parked_;
        s.textured = tx_.n;
        s.pending = up_.n;
        s.dying = dying_;
        s.slots = slots_locked();
        for (const Image* i = up_.head; i; i = i->up_next) s.pending_bytes += i->rgba.size();
        for (const Image* i = tx_.head; i; i = i->tx_next) s.texture_bytes += static_cast<size_t>(i->w) * i->h * 4;
        for (const Image* d = dead_; d; d = d->dead_next) s.texture_bytes += static_cast<size_t>(d->w) * d->h * 4;
        s.record_bytes = (images_.size() + dying_) * sizeof(Image);
        s.parks = parks_, s.refills = refills_, s.wakes = wakes_, s.uploads = uploads_;
        return s;
    }

private:
    struct Image {
        KilnHandle handle = 0;
        KilnOwner owner = 0;
        Kind kind = Kind::pixels;
        int w = 0, h = 0;
        img::Rect opaque{};
        Tex* tex = nullptr;            // created and dropped by frame_begin only
        std::vector<uint8_t> rgba;     // pixels waiting for their upload
        int32_t shown = img::kWaiting; // the published state (frame_begin)
        Residency res = Residency::resident;
        bool failed = false;           // uploaded without a descriptor set: never drawn (until parked and refilled)
        bool retire = false;           // parking: frame_begin retires its texture
        bool tex_dying = false;        // its texture was retired: the backend destroys it, then it goes
        bool woke = false;             // its owner was told since it was parked (again after kWakeGapMs)
        Wake wake = nullptr;           // reloadable
        uint64_t digest = 0;
        uint64_t used_ms = 0, used_frame = 0, woke_ms = 0;
        uint64_t last_draw = 0;  // overlay submission that may still sample this texture
        bool in_up = false, in_tx = false;
        Image *up_prev = nullptr, *up_next = nullptr;  // waiting for an upload (arrival order)
        Image *tx_prev = nullptr, *tx_next = nullptr;  // holding a texture
        Image* dead_next = nullptr;                    // freed, its texture dying
    };
    struct List {
        Image* head = nullptr;
        Image* tail = nullptr;
        size_t n = 0;
    };

    Image* find_locked(KilnHandle h) const noexcept {
        const auto it = images_.find(h);
        return it == images_.end() ? nullptr : it->second;
    }
    bool insert_locked(Image* i) noexcept {
        try {
            if (!images_.emplace(i->handle, i).second) {  // a handle is never reused: a caller's bug
                delete i;
                return false;
            }
        } catch (...) {  // out of memory keeping it
            delete i;
            return false;
        }
        return true;
    }
    size_t slots_locked() const noexcept { return images_.size() - parked_ + dying_; }
    bool room_locked() const noexcept { return slots_locked() < budget_; }
    bool drawable_locked(const Image* i) const noexcept {
        return i->res == Residency::resident && i->tex && !i->tex_dying && i->shown == img::kReady;
    }
    Image* idle_locked(KilnOwner owner, uint64_t now) const noexcept {
        Image* best = nullptr;
        for (Image* i = tx_.head; i; i = i->tx_next) {
            if (i->owner != owner || !i->wake || i->res != Residency::resident || i->tex_dying) continue;
            if (now < i->used_ms + kIdleMs || frame_ < i->used_frame + kIdleFrames) continue;
            // A recreated device may have failed a previously published upload
            // nobody asks about again. It must not strand a slot indefinitely.
            if (i->failed) return i;
            if (!drawable_locked(i)) continue;
            if (!best || i->used_ms < best->used_ms || (i->used_ms == best->used_ms && i->handle < best->handle)) best = i;
        }
        return best;
    }
    int32_t shown_locked(const Image* i) const noexcept { return i->res == Residency::resident ? i->shown : img::kWaiting; }
    // A draw or a question: the image is in use now. A reloadable one that cannot draw for it (parked, or failed) tells
    // its owner, at most every kWakeGapMs.
    Wake use_locked(Image* i, uint64_t now) noexcept {
        if (now > i->used_ms) i->used_ms = now;
        i->used_frame = frame_;
        if (!i->wake || (i->res == Residency::resident && !i->failed)) return nullptr;
        if (i->woke && now < i->woke_ms + kWakeGapMs) return nullptr;
        i->woke = true;
        i->woke_ms = now;
        ++wakes_;
        return i->wake;
    }
    void start_parking_locked(Image* i) noexcept {
        i->res = Residency::parking;
        i->retire = true;
        i->shown = img::kWaiting;
        i->woke = false;
        ++parks_;
    }

    void push_up(Image* i) noexcept {
        if (i->in_up) return;
        i->up_prev = up_.tail;
        i->up_next = nullptr;
        (up_.tail ? up_.tail->up_next : up_.head) = i;
        up_.tail = i;
        i->in_up = true;
        ++up_.n;
    }
    void unlink_up(Image* i) noexcept {
        (i->up_prev ? i->up_prev->up_next : up_.head) = i->up_next;
        (i->up_next ? i->up_next->up_prev : up_.tail) = i->up_prev;
        i->up_prev = i->up_next = nullptr;
        i->in_up = false;
        --up_.n;
    }
    void push_tx(Image* i) noexcept {
        i->tx_prev = tx_.tail;
        i->tx_next = nullptr;
        (tx_.tail ? tx_.tail->tx_next : tx_.head) = i;
        tx_.tail = i;
        i->in_tx = true;
        ++tx_.n;
    }
    void unlink_tx(Image* i) noexcept {
        (i->tx_prev ? i->tx_prev->tx_next : tx_.head) = i->tx_next;
        (i->tx_next ? i->tx_next->tx_prev : tx_.tail) = i->tx_prev;
        i->tx_prev = i->tx_next = nullptr;
        i->in_tx = false;
        --tx_.n;
    }

    mutable std::mutex mu_;
    const size_t budget_;
    Gpu gpu_;
    std::unordered_map<KilnHandle, Image*> images_;  // every live record (parked ones too)
    List up_, tx_;
    Image* dead_ = nullptr;
    size_t parked_ = 0, dying_ = 0;
    uint64_t frame_ = 0;  // frames begun (kIdleFrames)
    uint64_t serial_ = 0;  // current overlay submission, separate from the idle frame count
    uint64_t parks_ = 0, refills_ = 0, wakes_ = 0, uploads_ = 0;
};

}  // namespace kui::imgreg
