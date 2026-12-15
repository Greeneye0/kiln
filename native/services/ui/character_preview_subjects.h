// SPDX-License-Identifier: MIT
#pragma once
#include <atomic>
#include <mutex>
#include <unordered_map>
#include "character_preview_inputs.h"
#include "services/kiln_world.h"

namespace kpreview {
// The equipment program may run on workers. Keep only value copies here and never enter the renderer or
// kiln.world with the mailbox locked. The recording side alone adds/removes entries, under g_preview_mu.
class Subjects {
    struct Entry {
        KilnObjectRef ref{};
        Inputs inputs{};
        unsigned missed = 0;
        bool fresh = false;
    };
    std::unordered_map<KilnHandle, Entry> entries_;
    std::mutex mu_;
    // Core allocates increasing, never recycled handles. A resolve already in flight cannot populate a new
    // request, including one that happens to have the same entity id after a change of world.
    std::atomic<KilnHandle> through_{0};

public:
    void add(KilnHandle h, const KilnObjectRef& ref) {
        std::lock_guard lock(mu_);
        entries_[h] = Entry{ref};
        through_.store(h, std::memory_order_release);
    }
    template<class IsLive> void prune(IsLive live) {
        if (!through()) return;
        std::lock_guard lock(mu_);
        for (auto it = entries_.begin(); it != entries_.end();) {
            if (!live(it->first)) it = entries_.erase(it);
            else ++it;
        }
        if (entries_.empty()) through_.store(0, std::memory_order_release);
    }
    KilnHandle through() const { return through_.load(std::memory_order_acquire); }
    bool wanted(KilnHandle through, KilnEntity id) {
        std::lock_guard lock(mu_);
        for (const auto& [h, e] : entries_)
            if (h <= through && e.ref.entity == id) return true;
        return false;
    }
    void publish(KilnHandle through, KilnEntity id, const Inputs& copy) {
        std::lock_guard lock(mu_);
        for (auto& [h, e] : entries_) {
            if (h > through || e.ref.entity != id) continue;
            const auto previous = e.inputs.sequence;
            e.inputs = copy;
            e.inputs.sequence = previous + 1;
            e.fresh = true;
        }
    }
    // False denotes a local request. A subject with no current inputs always returns true with sequence zero.
    bool read(KilnHandle h, KilnObjectRef& ref, Inputs& out) {
        if (!through()) return false;
        std::lock_guard lock(mu_);
        auto it = entries_.find(h);
        if (it == entries_.end()) return false;
        auto& e = it->second;
        ref = e.ref;
        // Allow two intervening record stages when presentation outpaces the equipment program.
        if (e.fresh) e.missed = 0;
        else if (e.missed < 3) ++e.missed;
        e.fresh = false;
        out = e.missed < 3 ? e.inputs : Inputs{};
        return true;
    }
};
}  // namespace kpreview
