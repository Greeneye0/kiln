// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14: the colour and depth a second camera draws into)
// gate: exempt kiln record (the pure part of scene_picture.cpp's view targets: numbers and references only)
// What a whole view of the game is drawn into: a colour and a depth image of the game's graph, made together or not at
// all, handed out for the frame being recorded and given back exactly once, when the graphics card is past the last
// frame that named them. The pure logic, host-tested over a fake Engine (tests/view_target_test.cpp).
//
// Each image owns its memory (the game's createTextureWithMemory, as its own preview's target does), so there is no plan
// ticket to balance beside the two references. A target has one fixed size; a view may draw into a part of it from its
// top left corner, another part every frame.
//
// Threads: keep, drop, retire, invalidate: any. pump, use, close: the game's render thread. No engine call is made with
// the lock held, and none while a frame's passes are recorded: images come and go in pump, before them.
#pragma once
#include <algorithm>
#include <atomic>
#include <cstdint>
#include <mutex>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "scene_picture_core.h"

namespace ktarget {
using kpicture::Call;
using kpicture::Ref;

struct Target {
    Ref color, depth;
    uint32_t width = 0, height = 0;
};
// allocate's depth here is a depth attachment a view can be drawn with; colour the format of the game's own view target.
using Engine = kpicture::Engine;

class Core {
    struct Entry {
        KilnOwner owner = 0;
        Target target;          // color and depth: both or neither
        uint64_t last_use = 0;  // the last game frame that names the images
        uint64_t retry = 0;     // no allocation before this frame
        uint64_t graph = 0;     // the device whose frame numbers these are, even after a failed allocation
        bool allocating = false;
        const char* why = "Waiting for the game to make room for the view.";
    };
    struct Dying {
        Ref ref;
        uint64_t last_use = 0;
    };
    Engine& e_;
    mutable std::mutex mu_;
    std::atomic<bool> busy_{false};
    std::unordered_map<uint64_t, Entry> entries_;
    std::unordered_set<KilnOwner> gone_;
    std::vector<Dying> dying_;
    uint64_t next_ = 0;
    bool off_ = false;

    void update() { busy_.store(!off_ && (!entries_.empty() || !dying_.empty()), std::memory_order_release); }
    void let_go(Entry& e) {
        for (Ref* r : {&e.target.color, &e.target.depth}) {
            if (*r) dying_.push_back({*r, e.last_use});
            *r = {};
        }
        e.graph = e.last_use = e.retry = 0;
        e.allocating = false;
    }
    void fault_locked() {
        // A leak is better than a second fault. The game's graph still owns every slot.
        off_ = true;
        entries_.clear();
        dying_.clear();
        update();
    }

public:
    explicit Core(Engine& engine) : e_(engine) {}
    bool busy() const { return busy_.load(std::memory_order_relaxed); }  // one relaxed load: pump has something to do
    bool off() const { std::lock_guard lock(mu_); return off_; }

    uint64_t keep(KilnOwner owner, uint32_t width, uint32_t height) {
        if (!owner || !width || !height) return 0;
        std::lock_guard lock(mu_);
        if (off_ || gone_.count(owner)) return 0;
        Entry& e = entries_[++next_];
        e.owner = owner;
        e.target.width = width;
        e.target.height = height;
        update();
        return next_;
    }
    bool drop(uint64_t id) {
        std::lock_guard lock(mu_);
        auto it = entries_.find(id);
        if (it == entries_.end()) return false;
        let_go(it->second);
        entries_.erase(it);
        update();
        return true;
    }
    void retire(KilnOwner owner) {
        std::lock_guard lock(mu_);
        if (!owner) return;
        gone_.insert(owner);
        for (auto it = entries_.begin(); it != entries_.end();) {
            if (it->second.owner != owner) { ++it; continue; }
            let_go(it->second);
            it = entries_.erase(it);
        }
        update();
    }
    // Another world or device: the targets stay and get new images.
    void invalidate() {
        std::lock_guard lock(mu_);
        for (auto& [id, e] : entries_) let_go(e);
        update();
    }

    // Before the passes of frame `next` are recorded.
    void pump(uint64_t graph, uint64_t next, uint64_t completed) {
        if (!busy() || !graph) return;
        struct Want { uint64_t id; uint32_t w, h; Ref color, depth; bool good; };
        std::vector<Want> wants;
        std::vector<Ref> done;
        {
            std::lock_guard lock(mu_);
            std::erase_if(dying_, [&](const Dying& d) {
                if (d.ref.graph != graph || completed < d.last_use) return false;
                done.push_back(d.ref);
                return true;
            });
            for (auto& [id, e] : entries_) {
                if (e.graph && e.graph != graph) let_go(e);
                e.graph = graph;
                if (e.target.color || e.allocating || next < e.retry) continue;
                wants.push_back({id, e.target.width, e.target.height, {}, {}, false});
                e.allocating = true;
            }
        }
        bool faulted = false;
        const auto give_back = [&](Ref& ref) {
            if (!faulted && ref && e_.release(graph, &ref) == Call::faulted) faulted = true;
        };
        const auto make = [&](const Want& w, bool depth, Ref* out) {
            const Call rc = faulted ? Call::failed : e_.allocate(graph, w.w, w.h, depth, out);
            faulted |= rc == Call::faulted;
            const bool good = rc == Call::ok && out->graph == graph && out->id;
            if (!good) *out = {};
            return good;
        };
        for (auto& ref : done) give_back(ref);
        for (auto& w : wants) {
            w.good = make(w, false, &w.color) && make(w, true, &w.depth);
            if (!w.good) give_back(w.color);  // one alone is no target, and nothing has named it yet
        }
        std::lock_guard lock(mu_);
        if (faulted) return fault_locked();
        for (auto& w : wants) {
            const auto it = entries_.find(w.id);
            if (it == entries_.end() || it->second.graph != graph) {  // dropped or invalidated during allocation
                if (w.good) dying_.push_back({w.color, 0}), dying_.push_back({w.depth, 0});
                continue;
            }
            Entry& e = it->second;
            e.allocating = false;
            if (!w.good) {
                e.retry = next + kpicture::kAllocateAgain;
                e.why = "The game could not make the images. Kiln tries again.";
                continue;
            }
            e.target.color = w.color;
            e.target.depth = w.depth;
            e.last_use = 0;
        }
        update();
    }
    // The images for a view recorded now in `graph` and `frame`. False: not yet, `why` says why. Marks their use.
    bool use(uint64_t id, uint64_t graph, uint64_t frame, Target* out, const char** why) {
        std::lock_guard lock(mu_);
        const auto it = entries_.find(id);
        const auto no = [&](const char* text) { if (why) *why = text; return false; };
        if (it == entries_.end()) return no(off_ ? "The game's images are off after a failed call." : "The view has ended.");
        Entry& e = it->second;
        if (!e.target.color) return no(e.why);
        if (e.target.color.graph != graph || !frame) return no("The graphics device changed.");
        *out = e.target;
        e.last_use = std::max(e.last_use, frame);
        return true;
    }
    // The game closes `graph`: the last moment to give its images back.
    void close(uint64_t graph) {
        std::vector<Ref> refs;
        {
            std::lock_guard lock(mu_);
            for (auto& [id, e] : entries_) if (e.graph == graph) let_go(e);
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
    struct Counts { size_t entries, images, dying; };
    Counts counts() const {
        std::lock_guard lock(mu_);
        Counts c{entries_.size(), 0, dying_.size()};
        for (const auto& [id, e] : entries_) c.images += bool(e.target.color) + bool(e.target.depth);
        return c;
    }
};
}  // namespace ktarget
