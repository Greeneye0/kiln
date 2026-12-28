// SPDX-License-Identifier: MIT
// gate: binder localRender (work_time.cpp's pure part: sums of times it is handed; it reads nothing itself)
// What one frame of the game cost: the pure part of work_time.cpp. The service hands over Kiln's own processor time per
// part and the game's time stamps of its graphics work; this adds up whole frames and the share of each second view.
//
// The game gives every command list of a frame a numbered pair of stamps, on the one thread that records them. So the
// lists a view's drawing began are the pairs numbered between its start and its end, and nothing of Kiln's has to be
// written into the game's lists. The pairs of a frame can be read once its frame slot is used again, frames later.
//
// Nothing is counted before somebody asks, nor once nobody asked for kReadMs. A number is known or it is not: a frame
// with more lists than the game has pairs for, a pair without its stamps or stamps out of order make a sum unknown,
// never smaller.
#pragma once
#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <mutex>
#include <vector>

namespace kwork {
enum class Part : uint32_t { pictures, copies, meshes, views, count };
constexpr uint64_t kReadMs = 2000;  // limit: how long one question keeps the measuring on (ms)
constexpr uint32_t kFrames = 16;    // gpu_frames_core.h accepts up to sixteen slots
constexpr uint32_t kViewsKept = 64; // limit: second views whose last drawing is remembered; the oldest goes first

struct Stamps {
    uint64_t begin = 0, end = 0;  // nanoseconds
    bool there = false;           // both were written
};
struct Report {
    uint64_t frame = 0;  // 0: no whole frame yet
    bool gpu = false;    // gpu_ns is known
    uint64_t gpu_ns = 0;
    std::array<uint64_t, static_cast<size_t>(Part::count)> own{};
    uint64_t view_frame = 0;  // the asked view's last measured drawing, 0: none
    bool view_gpu = false;
    uint64_t view_ns = 0;
    uint32_t pairs = 0, view_pairs = 0;  // the lists the game timed in the frame, and in that drawing
};

class Core {
    struct Span {
        uint64_t view = 0;
        uint32_t first = 0, last = 0;
    };
    struct Frame {
        uint64_t number = 0;  // 0: free
        Report report;
        std::vector<Span> spans;
    };
    struct Last {
        uint64_t view = 0, frame = 0, ns = 0;
        bool known = false;
        uint32_t pairs = 0;
    };

    std::atomic<bool> wanted_{false};
    mutable std::mutex mu_;
    uint64_t until_ = 0, current_ = 0;
    std::array<Frame, kFrames> frames_;
    Report latest_;
    std::vector<Last> views_;

    Frame* find(uint64_t number) {
        Frame& f = frames_[number % kFrames];
        return number && f.number == number ? &f : nullptr;
    }
    void stop() {
        wanted_.store(false, std::memory_order_relaxed);
        until_ = current_ = 0;
        for (auto& f : frames_) f = {};
        latest_ = {};
        views_ = {};
    }
    // The pairs [first, last) of a frame that gave out `pairs`; false: not all of them are known.
    static bool sum(const Stamps* stamps, uint32_t pairs, uint32_t limit, uint32_t first, uint32_t last, uint64_t* out) {
        *out = 0;
        // The game stops counting at the limit: from there on a list without a pair cannot be told from none.
        if (!stamps || first >= last || last > pairs || last >= limit) return false;
        for (uint32_t i = first; i < last; ++i) {
            if (!stamps[i].there || stamps[i].end < stamps[i].begin) return false;
            const uint64_t ns = stamps[i].end - stamps[i].begin;
            if (ns > INT64_MAX - *out) return false;  // the ABI uses signed ns, negative means unknown
            *out += ns;
        }
        return true;
    }
    void publish(Frame& f) {
        latest_ = f.report;
        f.number = 0;
        f.spans.clear();  // keep capacity for the next turn of this slot
    }

public:
    // One relaxed load: all a frame costs that nobody measures.
    bool wanted() const { return wanted_.load(std::memory_order_relaxed); }

    // Any thread: the newest whole frame, and `view`'s last drawing. Starts or prolongs the measuring.
    Report read(uint64_t now_ms, uint64_t view = 0) {
        std::lock_guard lock(mu_);
        if (until_ && now_ms >= until_) stop();  // no frames while the window was minimised
        until_ = now_ms + kReadMs;
        wanted_.store(true, std::memory_order_relaxed);
        Report out = latest_;
        for (const Last& v : views_)
            if (view && v.view == view) out.view_frame = v.frame, out.view_gpu = v.known, out.view_ns = v.ns, out.view_pairs = v.pairs;
        return out;
    }
    // The render thread, before anything of frame `number` is recorded. `stamps`: finished() will come for it. False:
    // nobody asks any more, everything counted is gone.
    bool frame(uint64_t number, uint64_t now_ms, bool stamps) {
        std::lock_guard lock(mu_);
        if (!wanted_.load(std::memory_order_relaxed)) return false;
        if (now_ms >= until_) return stop(), false;
        if (number == current_) return true;
        current_ = number;
        Frame& f = frames_[number % kFrames];
        f.spans.clear();
        f.number = number;
        f.report = {};
        f.report.frame = number;
        // Without the game's stamps the processor's share still counts: the frame before is complete by now.
        if (!stamps)
            if (Frame* done = find(number - 1)) publish(*done);
        return true;
    }
    // Kiln's own work in a frame (0: the current one). Only frames counted from their start take it.
    void own(Part part, uint64_t frame, uint64_t ns) {
        std::lock_guard lock(mu_);
        if (Frame* f = find(frame ? frame : current_)) f->report.own[static_cast<size_t>(part)] += ns;
    }
    // A second view drew: its lists carry the pairs [first, last) of that frame.
    void drew(uint64_t view, uint64_t frame, uint32_t first, uint32_t last) {
        std::lock_guard lock(mu_);
        Frame* f = find(frame);
        if (f && view) f->spans.push_back({view, first, last});
    }
    // The graphics card is done with the frame and its stamps are about to be cleared. `stamps`: `pairs` of them, null:
    // they could not be read. `limit`: how many pairs the game has for a frame.
    void finished(uint64_t frame, const Stamps* stamps, uint32_t pairs, uint32_t limit) {
        std::lock_guard lock(mu_);
        Frame* f = find(frame);
        if (!f) return;
        for (size_t i = 0; i < f->spans.size(); ++i) {
            const uint64_t view = f->spans[i].view;
            Last done{view, frame, 0, true, 0};
            for (size_t k = i; k < f->spans.size(); ++k) {  // a view drawn twice in a frame counts once, whole
                if (f->spans[k].view != view) continue;
                uint64_t ns = 0;
                done.pairs += f->spans[k].last > f->spans[k].first ? f->spans[k].last - f->spans[k].first : 0;
                done.known &= sum(stamps, pairs, limit, f->spans[k].first, f->spans[k].last, &ns);
                if (ns > INT64_MAX - done.ns) done.known = false;
                else done.ns += ns;
                f->spans[k].view = 0;
            }
            if (!view) continue;
            if (!done.known) done.ns = 0;
            std::erase_if(views_, [&](const Last& v) { return v.view == view; });
            if (views_.size() >= kViewsKept) views_.erase(views_.begin());
            views_.push_back(done);
        }
        f->report.pairs = pairs;
        f->report.gpu = sum(stamps, pairs, limit, 0, pairs, &f->report.gpu_ns);
        if (!f->report.gpu) f->report.gpu_ns = 0;
        publish(*f);
    }
    // The device or the world went away: numbers of frames start again.
    void reset() {
        std::lock_guard lock(mu_);
        for (auto& f : frames_) f = {};
        current_ = 0;
        latest_ = {};
        views_ = {};
    }
    void close() {
        std::lock_guard lock(mu_);
        stop();
    }
};
}  // namespace kwork
