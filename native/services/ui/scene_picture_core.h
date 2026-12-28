// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14: a game-owned picture of the scene kept between frames, its
// camera corrected after the view's call)
// gate: exempt kiln record (the pure part of scene_picture.cpp: numbers and references, no engine pointer is followed)
// A game picture kept for the game's own passes: colour, matched depth, the camera, the game's frame number and the
// size used, as one thing. The pure logic, host-tested over a fake Engine (tests/scene_picture_test.cpp).
//
// One record a render texture that something in the game's frame shows (a lease). Its images belong to the game's
// graph, so the game's own barrier tracker moves them between Kiln's copy and the passes that sample them. Every copy
// goes through one image pair: copies and draws run on the graphics queue in the order they were recorded, so a draw
// sees exactly the copy recorded before it. What a reader gets is that copy's description, never "this frame's".
//
// Threads: bind, unbind, drop, retire, invalidate, latest: any. pump, begin, abandon, pose, sample, close: the game's
// render thread. executed: the game's command executor. No engine call is made with the lock held.
#pragma once
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <limits>
#include <mutex>
#include <span>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "kiln_api.h"

namespace kpicture {

struct Ref {  // the game's 16-byte image reference: {graph, slot}
    uint64_t graph = 0, id = 0;
    explicit operator bool() const { return graph && id; }
    bool operator==(const Ref&) const = default;
};
struct Camera {  // the matrices of the view's own call, with its temporal offset
    float view[16]{}, projection[16]{};
    bool valid() const {
        for (float f : view) if (!std::isfinite(f)) return false;
        for (float f : projection) if (!std::isfinite(f)) return false;
        return projection[0] != 0 && projection[5] != 0;
    }
};
// Everything that has to stay together for one finished picture.
struct Description {
    uint64_t serial = 0;        // Kiln's number of this copy (0: none)
    uint64_t view = 0;          // the second view that drew it (0: the player's own)
    uint64_t frame = 0;         // the game's frame number it was recorded in
    uint32_t session = 0;
    uint32_t width = 0, height = 0;  // the used part of the image, from its top left corner
    float window[4]{0, 0, 1, 1};     // the part of the view it holds
    float exposure = 0;              // of the colour copied (0: not known)
    bool depth = false;              // the depth image holds the same texels
    bool posed = false;              // camera is this picture's
    Camera camera;
};
struct Shown {
    Ref color, depth;
    uint32_t width = 0, height = 0;  // the images
    Description picture;
};
// One picture a pass writes: both images are declared for the copy before Kiln's command is appended.
struct Write {
    uint64_t serial = 0;
    KilnHandle texture = 0;
    Ref color, depth;
    uint32_t width = 0, height = 0;  // the used part
};

// The used part of a w x h image for a source window of render_w x render_h: texel for texel where it fits, else the
// image's whole side. False: nothing to copy.
inline bool used_size(const float (&window)[4], uint32_t render_w, uint32_t render_h, uint32_t w, uint32_t h,
                      uint32_t* used_w, uint32_t* used_h) {
    if (!render_w || !render_h || !w || !h) return false;
    for (float f : window) if (!std::isfinite(f)) return false;
    const auto side = [](float a, float b, uint32_t render, uint32_t image) -> uint32_t {
        const double texels = (double{std::clamp(b, 0.f, 1.f)} - std::clamp(a, 0.f, 1.f)) * render;
        if (!(texels > 0)) return 0;
        return std::clamp(uint32_t(std::lround(texels)), 1u, image);
    };
    *used_w = side(window[0], window[2], render_w, w);
    *used_h = side(window[1], window[3], render_h, h);
    return *used_w && *used_h;
}

enum class Call : uint8_t { ok, failed, faulted };
struct Engine {
    virtual ~Engine() = default;
    virtual Call allocate(uint64_t graph, uint32_t width, uint32_t height, bool depth, Ref* out) = 0;
    virtual Call release(uint64_t graph, Ref* ref) = 0;
};

inline constexpr char kNoPicture[] = "Waiting for a finished capture of the world into this texture.";
inline constexpr uint32_t kWritesAPass = 4;        // the textures one pass copies (render_texture_core.h kFrameCaptures)
inline constexpr uint64_t kAllocateAgain = 60;     // render frames until another try after the game made no image

class Core {
    struct Made {
        Description what;
        bool executed = false;
    };
    struct Entry {
        KilnOwner owner = 0;
        uint32_t width = 0, height = 0, leases = 0, depth_leases = 0;
        Ref color, depth;
        uint64_t last_use = 0;    // the last game frame that names the images
        uint64_t retry = 0;       // no allocation before this frame
        bool allocating = false;
        bool defined = false;     // the GPU finished at least one copy: the image holds texels
        std::vector<Made> made;   // oldest first; the last one is what a pass recorded now would sample
        const char* why = "Waiting for the game to make room for the picture.";
    };
    struct Lease {
        KilnHandle texture = 0;
        bool depth = false;
    };
    struct Dying {
        Ref ref;
        uint64_t last_use = 0;
    };
    Engine& e_;
    mutable std::mutex mu_;
    std::atomic<bool> busy_{false}, leased_{false}, unposed_{false};
    std::unordered_map<KilnHandle, Entry> entries_;   // by render texture
    std::unordered_map<uint64_t, Lease> leases_;
    std::unordered_set<KilnOwner> gone_;
    std::vector<Dying> dying_;
    uint64_t next_lease_ = 0, serial_ = 0;
    bool off_ = false;

    void update() {
        leased_.store(!off_ && !leases_.empty(), std::memory_order_release);
        busy_.store(!off_ && (!entries_.empty() || !dying_.empty()), std::memory_order_release);
        if (entries_.empty()) unposed_.store(false, std::memory_order_relaxed);
    }
    void let_go(Entry& e) {
        for (Ref* r : {&e.color, &e.depth}) {
            if (*r) dying_.push_back({*r, e.last_use});
            *r = {};
        }
        e.made.clear();
        e.defined = false;
    }
    void unbind_locked(std::unordered_map<uint64_t, Lease>::iterator it) {
        const auto lease = it->second;
        leases_.erase(it);
        auto at = entries_.find(lease.texture);
        if (at == entries_.end()) return;
        Entry& e = at->second;
        e.leases -= e.leases != 0;
        if (lease.depth) e.depth_leases -= e.depth_leases != 0;
        if (e.leases) return;
        let_go(e);
        entries_.erase(at);
    }
    void fault_locked() {
        // A leak is better than a second fault. The game's graph still owns every slot.
        off_ = true;
        entries_.clear();
        leases_.clear();
        dying_.clear();
        update();
    }
    Entry* find(KilnHandle texture) {
        auto it = entries_.find(texture);
        return it == entries_.end() ? nullptr : &it->second;
    }

public:
    explicit Core(Engine& engine) : e_(engine) {}
    // One relaxed load each, for links that run every frame.
    bool busy() const { return busy_.load(std::memory_order_relaxed); }      // the pump has something to do
    bool leased() const { return leased_.load(std::memory_order_relaxed); }  // a pass may have a picture to write
    bool unposed() const { return unposed_.load(std::memory_order_relaxed); }  // a view's end has a camera to give
    bool off() const { std::lock_guard lock(mu_); return off_; }

    // Keeps a picture of `texture` for the game's passes until unbind. 0: the owner has gone or the pictures are off.
    uint64_t bind(KilnOwner owner, KilnHandle texture, uint32_t width, uint32_t height, bool depth) {
        if (!owner || !texture || !width || !height) return 0;
        std::lock_guard lock(mu_);
        if (off_ || gone_.count(owner)) return 0;
        Entry& e = entries_[texture];
        if (!e.leases) {
            e.owner = owner;
            e.width = width;
            e.height = height;
        }
        ++e.leases;
        e.depth_leases += depth;
        leases_[++next_lease_] = {texture, depth};
        update();
        return next_lease_;
    }
    bool unbind(uint64_t lease) {
        std::lock_guard lock(mu_);
        auto it = leases_.find(lease);
        if (it == leases_.end()) return false;
        unbind_locked(it);
        update();
        return true;
    }
    // The render texture ended (released, its world or device went): its leases answer nothing from now on.
    void drop(KilnHandle texture) {
        std::lock_guard lock(mu_);
        auto it = entries_.find(texture);
        if (it == entries_.end()) return;
        let_go(it->second);
        entries_.erase(it);
        std::erase_if(leases_, [&](const auto& l) { return l.second.texture == texture; });
        update();
    }
    void retire(KilnOwner owner) {
        std::lock_guard lock(mu_);
        if (!owner) return;
        gone_.insert(owner);
        for (auto it = entries_.begin(); it != entries_.end();) {
            if (it->second.owner != owner) { ++it; continue; }
            const auto texture = it->first;
            let_go(it->second);
            it = entries_.erase(it);
            std::erase_if(leases_, [&](const auto& l) { return l.second.texture == texture; });
        }
        update();
    }
    // Another world or device: what was copied is of the old one. The leases stay and wait for a new picture.
    void invalidate() {
        std::lock_guard lock(mu_);
        for (auto& [h, e] : entries_) let_go(e);
        update();
    }

    // The game's render thread, before its frame is recorded.
    void pump(uint64_t graph, uint64_t next, uint64_t completed) {
        if (!busy() || !graph) return;
        struct Want { KilnHandle texture; uint32_t w, h; bool depth; Ref ref; Call result; };
        std::vector<Want> wants;
        std::vector<Ref> done;
        {
            std::lock_guard lock(mu_);
            std::erase_if(dying_, [&](const Dying& d) {
                if (d.ref.graph != graph || completed < d.last_use) return false;
                done.push_back(d.ref);
                return true;
            });
            for (auto& [texture, e] : entries_) {
                if (e.color && e.color.graph != graph) let_go(e);
                for (auto it = e.made.begin(); it != e.made.end();) {
                    const bool passed = it->what.frame <= completed;
                    // The GPU is past that frame and the executor never saw the command: nothing was copied.
                    if (passed && !it->executed) { it = e.made.erase(it); continue; }
                    if (passed) e.defined = true;
                    ++it;
                }
                // Only the newest one can still be asked for, and the one a pending copy would fall back to.
                while (e.made.size() > 1 && e.made[1].executed && e.made[1].what.frame <= completed)
                    e.made.erase(e.made.begin());
                if (e.allocating || next < e.retry) continue;
                if (!e.color) wants.push_back({texture, e.width, e.height, false, {}, Call::failed});
                else if (e.depth_leases && !e.depth) wants.push_back({texture, e.width, e.height, true, {}, Call::failed});
                else continue;
                e.allocating = true;
            }
        }
        bool faulted = false;
        for (auto& ref : done)
            if (!faulted && e_.release(graph, &ref) == Call::faulted) faulted = true;
        for (auto& w : wants)
            if (!faulted && (w.result = e_.allocate(graph, w.w, w.h, w.depth, &w.ref)) == Call::faulted) faulted = true;
        std::lock_guard lock(mu_);
        if (faulted) return fault_locked();
        for (auto& w : wants) {
            Entry* e = find(w.texture);
            const bool good = w.result == Call::ok && w.ref.graph == graph && w.ref.id;
            // Released, or released and bound again with another size while the game made the image.
            const bool mine = e && e->allocating && e->width == w.w && e->height == w.h && !(w.depth ? e->depth : e->color);
            if (e) e->allocating = false;
            if (!mine) {
                if (good) dying_.push_back({w.ref, 0});
                continue;
            }
            if (!good) {
                e->retry = next + kAllocateAgain;
                e->why = "The game could not make the image. Kiln tries again.";
                continue;
            }
            (w.depth ? e->depth : e->color) = w.ref;
            e->why = kNoPicture;
        }
        update();
    }

    // The scene tap: `texture` gets a copy in the pass being recorded. `what` comes with the size the view was drawn at
    // as its width and height; the picture's used size follows from it and the image. False: not kept, or no image yet.
    bool begin(KilnHandle texture, uint64_t graph, const Description& what, Write* out) {
        if (!leased()) return false;
        std::lock_guard lock(mu_);
        Entry* e = find(texture);
        Made m{what, false};
        if (!e || !what.frame || !e->color || e->color.graph != graph ||
            !used_size(what.window, what.width, what.height, e->width, e->height, &m.what.width, &m.what.height)) return false;
        m.what.serial = ++serial_;
        m.what.depth = what.depth && e->depth;
        m.what.posed = false;
        *out = {m.what.serial, texture, e->color, m.what.depth ? e->depth : Ref{}, m.what.width, m.what.height};
        e->made.push_back(m);
        e->last_use = std::max(e->last_use, what.frame);
        unposed_.store(true, std::memory_order_relaxed);
        return true;
    }
    // Something of the game's frame shows this texture and its image is there or on its way: a single capture waits for
    // the pass that can fill both.
    bool expects(KilnHandle texture) const {
        if (!leased()) return false;
        std::lock_guard lock(mu_);
        const auto it = entries_.find(texture);
        return it != entries_.end() && (it->second.color || !it->second.retry);
    }
    // No command was appended for it after all.
    void abandon(uint64_t serial) {
        std::lock_guard lock(mu_);
        for (auto& [h, e] : entries_) std::erase_if(e.made, [&](const Made& m) { return m.what.serial == serial; });
    }
    // Kiln's command ran and recorded the copy into the game's command buffer.
    void executed(uint64_t serial) {
        std::lock_guard lock(mu_);
        for (auto& [h, e] : entries_)
            for (auto& m : e.made) if (m.what.serial == serial) m.executed = true;
    }
    // The view's call returned: only now do its matrices belong to the pictures it recorded in this frame.
    void pose(uint64_t view, uint64_t frame, const Camera& camera) {
        if (!unposed()) return;
        const bool valid = camera.valid();
        bool left = false;
        std::lock_guard lock(mu_);
        for (auto& [h, e] : entries_)
            for (auto& m : e.made) {
                if (m.what.posed) continue;
                if (m.what.view != view || m.what.frame != frame) { left |= m.what.frame >= frame; continue; }
                if (!valid) continue;
                m.what.camera = camera;
                m.what.posed = true;
            }
        unposed_.store(left, std::memory_order_relaxed);
    }
    // The picture a pass recorded now in `graph` and `frame` samples: the latest copy recorded before it. The first one
    // waits until the GPU finished it, so an image without texels is never shown. Marks the images' use.
    bool sample(uint64_t lease, uint64_t graph, uint64_t frame, Shown* out, const char** why) {
        std::lock_guard lock(mu_);
        const auto l = leases_.find(lease);
        Entry* e = l == leases_.end() ? nullptr : find(l->second.texture);
        const auto no = [&](const char* text) { if (why) *why = text; return false; };
        if (!e) return no(off_ ? "The game's images are off after a failed call." : "The texture has ended.");
        if (!e->color) return no(e->why);
        if (e->color.graph != graph || !frame) return no("The graphics device changed.");
        if (!e->defined || e->made.empty()) return no(kNoPicture);
        const auto& m = e->made.back().what;
        *out = {e->color, m.depth ? e->depth : Ref{}, e->width, e->height, m};
        e->last_use = std::max(e->last_use, frame);
        return true;
    }
    // Any thread, for reading: the same choice without a use. False: none yet, `why` says why.
    bool latest(uint64_t lease, Description* out, const char** why) const {
        std::lock_guard lock(mu_);
        const auto l = leases_.find(lease);
        const auto it = l == leases_.end() ? entries_.end() : entries_.find(l->second.texture);
        const auto no = [&](const char* text) { if (why) *why = text; return false; };
        if (it == entries_.end()) return no(off_ ? "The game's images are off after a failed call." : "The texture has ended.");
        const Entry& e = it->second;
        if (!e.defined || e.made.empty()) return no(e.color ? kNoPicture : e.why);
        *out = e.made.back().what;
        return true;
    }
    // The game closes `graph`: the last legal moment to give its images back. Its device owns the free queue.
    void close(uint64_t graph) {
        std::vector<Ref> refs;
        {
            std::lock_guard lock(mu_);
            for (auto& [h, e] : entries_) if (e.color.graph == graph || e.depth.graph == graph) let_go(e);
            std::erase_if(dying_, [&](const Dying& d) {
                if (d.ref.graph != graph) return false;
                refs.push_back(d.ref);
                return true;
            });
        }
        bool faulted = false;
        for (auto& ref : refs) if (!faulted && e_.release(graph, &ref) == Call::faulted) faulted = true;
        std::lock_guard lock(mu_);
        if (faulted) fault_locked();
        else update();
    }
    struct Counts { size_t entries, leases, images, dying, made; };
    Counts counts() const {
        std::lock_guard lock(mu_);
        Counts c{entries_.size(), leases_.size(), 0, dying_.size(), 0};
        for (const auto& [h, e] : entries_) c.images += bool(e.color) + bool(e.depth), c.made += e.made.size();
        return c;
    }
};
}  // namespace kpicture
