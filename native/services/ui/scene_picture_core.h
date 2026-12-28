// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14: a game-owned picture of the scene kept between frames, its
// camera corrected after the view's call)
// gate: exempt kiln record (the pure part of scene_picture.cpp: numbers and references, no engine pointer is followed)
// A game picture kept for the game's own passes: colour, matched depth, the camera, the game's frame number and the
// size used, as one thing. The pure logic, host-tested over a fake Engine (tests/scene_picture_test.cpp).
//
// One record a render texture that something in the game's frame shows (a lease). Its images belong to the game's
// graph, so the game's own barrier tracker moves them between Kiln's copy and the passes that sample them. Every copy
// gets a free slot. Only the pump promotes executed copies after completion. A draw and a reader always get the same
// finished slot, even if a newer pass is in progress, skipped or cancelled.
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
    struct Slot {
        Ref color, depth;
        Description what;
        bool executed = false;
    };
    struct Entry {
        KilnOwner owner = 0;
        uint32_t width = 0, height = 0, leases = 0, depth_leases = 0;
        uint64_t graph = 0;
        uint64_t last_use = 0;    // the last game frame that names the images
        uint64_t retry = 0;       // no allocation before this frame
        bool allocating = false;
        static constexpr size_t none = SIZE_MAX;
        size_t published = none;
        std::vector<Slot> slots;  // one published, plus at most one per frame in flight
        size_t free_slot() const {
            for (size_t i = 0; i < slots.size(); ++i) if (!slots[i].what.serial) return i;
            return none;
        }
        void finish(uint64_t completed) {
            for (size_t i = 0; i < slots.size(); ++i) {
                auto& s = slots[i];
                if (i == published || !s.what.serial || s.what.frame > completed) continue;
                if (s.executed && (published == none || slots[published].what.serial < s.what.serial)) {
                    if (published != none) slots[published].what.serial = 0;
                    published = i;
                } else s.what.serial = 0;
            }
        }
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
        for (const auto& s : e.slots)
            for (const auto& ref : {s.color, s.depth}) if (ref) dying_.push_back({ref, e.last_use});
        e.slots.clear();
        e.published = Entry::none;
        e.graph = e.last_use = e.retry = 0;
        e.allocating = false;
        e.why = "Waiting for the game to make room for the picture.";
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
        if (e.leases && (e.owner != owner || e.width != width || e.height != height)) return 0;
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
    void pump(uint64_t graph, uint64_t next, uint64_t completed, uint32_t flight = 2) {
        if (!busy() || !graph) return;
        struct Want { KilnHandle texture; size_t slot; uint32_t w, h; bool color, depth; Ref rgb{}, z{}; };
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
                if (e.graph && e.graph != graph) let_go(e);
                e.graph = graph;
                e.finish(completed);
                if (e.allocating || next < e.retry) continue;
                size_t i = e.free_slot();
                if (i == Entry::none) {
                    if (e.slots.size() > flight) continue;
                    i = e.slots.size();
                    e.slots.emplace_back();
                }
                const auto& s = e.slots[i];
                const bool depth = e.depth_leases && !s.depth;
                if (s.color && !depth) continue;
                wants.push_back({texture, i, e.width, e.height, !s.color, depth});
                e.allocating = true;
            }
        }
        bool faulted = false;
        for (auto& ref : done)
            if (!faulted && e_.release(graph, &ref) == Call::faulted) faulted = true;
        if (done.empty() && wants.empty()) return;
        for (auto& w : wants) {
            auto make = [&](bool depth, Ref& ref) {
                if (faulted) return;
                const auto result = e_.allocate(graph, w.w, w.h, depth, &ref);
                faulted = result == Call::faulted;
                if (result != Call::ok || ref.graph != graph) ref = {};
            };
            if (w.color) make(false, w.rgb);
            if (w.depth && (!w.color || w.rgb)) make(true, w.z);
        }
        std::lock_guard lock(mu_);
        if (faulted) return fault_locked();
        for (auto& w : wants) {
            Entry* e = find(w.texture);
            if (!e || !e->allocating || e->graph != graph || w.slot >= e->slots.size()) {
                for (const auto& ref : {w.rgb, w.z}) if (ref) dying_.push_back({ref, 0});
                continue;
            }
            e->allocating = false;
            Slot& s = e->slots[w.slot];
            if (w.rgb) s.color = w.rgb;
            if (w.z) s.depth = w.z;
            if (!s.color || (w.depth && !s.depth)) {
                e->retry = next + kAllocateAgain;
                e->why = "The game could not make the image. Kiln tries again.";
                continue;
            }
            e->retry = 0;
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
        if (!e || !what.frame || e->graph != graph) return false;
        const auto i = e->free_slot();
        if (i == Entry::none || !e->slots[i].color) return false;
        auto& s = e->slots[i];
        Description d = what;
        if (!used_size(what.window, what.width, what.height, e->width, e->height, &d.width, &d.height)) return false;
        d.serial = ++serial_;
        d.depth = what.depth && e->depth_leases && s.depth;
        d.posed = false;
        s.what = d;
        s.executed = false;
        *out = {d.serial, texture, s.color, d.depth ? s.depth : Ref{}, d.width, d.height};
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
        return it != entries_.end() && (!it->second.retry || it->second.published != Entry::none);
    }
    // No command was appended for it after all.
    void abandon(uint64_t serial) {
        std::lock_guard lock(mu_);
        for (auto& [h, e] : entries_)
            for (auto& s : e.slots) if (!s.executed && s.what.serial == serial) s.what.serial = 0;
    }
    // A queued command can outlive the view, graph or lease that declared its images.
    bool pending(KilnHandle texture, uint64_t serial) {
        std::lock_guard lock(mu_);
        Entry* e = find(texture);
        if (e && serial)
            for (const auto& s : e->slots) if (s.what.serial == serial) return !s.executed;
        return false;
    }
    // Kiln's command ran and recorded the copy into the game's command buffer.
    void executed(uint64_t serial) {
        std::lock_guard lock(mu_);
        for (auto& [h, e] : entries_)
            for (auto& s : e.slots) if (s.what.serial == serial) s.executed = true;
    }
    // The view's call returned: only now do its matrices belong to the pictures it recorded in this frame.
    void pose(uint64_t view, uint64_t frame, const Camera& camera) {
        if (!unposed()) return;
        const bool valid = camera.valid();
        bool left = false;
        std::lock_guard lock(mu_);
        for (auto& [h, e] : entries_)
            for (auto& m : e.slots) {
                if (!m.what.serial || m.what.posed) continue;
                if (m.what.view != view || m.what.frame != frame) { left |= m.what.frame >= frame; continue; }
                if (!valid) continue;
                m.what.camera = camera;
                m.what.posed = true;
            }
        unposed_.store(left, std::memory_order_relaxed);
    }
    // A later pass in the same frame still gets the last completed copy. Marks the images' use.
    bool sample(uint64_t lease, uint64_t graph, uint64_t frame, Shown* out, const char** why) {
        std::lock_guard lock(mu_);
        const auto l = leases_.find(lease);
        Entry* e = l == leases_.end() ? nullptr : find(l->second.texture);
        const auto no = [&](const char* text) { if (why) *why = text; return false; };
        if (!e) return no(off_ ? "The game's images are off after a failed call." : "The texture has ended.");
        if (e->published == Entry::none) return no(e->why);
        if (e->graph != graph || !frame) return no("The graphics device changed.");
        const auto& s = e->slots[e->published];
        *out = {s.color, s.what.depth ? s.depth : Ref{}, e->width, e->height, s.what};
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
        if (e.published == Entry::none) return no(e.why);
        *out = e.slots[e.published].what;
        return true;
    }
    // The game closes `graph`: the last legal moment to give its images back. Its device owns the free queue.
    void close(uint64_t graph) {
        std::vector<Ref> refs;
        {
            std::lock_guard lock(mu_);
            for (auto& [h, e] : entries_) if (e.graph == graph) let_go(e);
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
        for (const auto& [h, e] : entries_)
            for (const auto& s : e.slots) c.images += bool(s.color) + bool(s.depth), c.made += s.what.serial != 0;
        return c;
    }
};
}  // namespace kpicture
