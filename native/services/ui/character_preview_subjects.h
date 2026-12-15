// SPDX-License-Identifier: MIT
#pragma once
#include <atomic>
#include <mutex>
#include <unordered_map>
#include "character_preview_inputs.h"
#include "services/kiln_world.h"

namespace kpreview {
struct TemplateIdentity {
    bool has_template = false;
    std::array<uint8_t, 16> uuid{};
    bool operator==(const TemplateIdentity&) const = default;
};

// Update only compares the primary GUID and writes shader parameters when the corresponding
// flag is set. Keep the small subset of the previous appearance it cannot clear in place.
struct ModelState {
    std::array<std::array<uint8_t, 16>, 32> secondary{};
    uint32_t colors = 0;
    bool hair = false, beard = false;
    bool needs_reset(const ModelState& next) const {
        return (colors & ~next.colors) || (hair && !next.hair) || (beard && !next.beard) || secondary != next.secondary;
    }
};

// Equipment and lifetime callbacks may run on workers. Keep only value copies here. Never call kiln.world
// or the renderer while holding this lock. Creates, reference updates and pruning run under g_preview_mu.
class Subjects {
    struct Entry {
        KilnObjectRef ref{};
        TemplateIdentity tmpl{};
        Inputs inputs{};
        ModelState models{};
        unsigned missed = 0;
        bool fresh = false;
    };
    std::unordered_map<KilnHandle, Entry> entries_;
    std::mutex mu_;
    // Core allocates increasing, never recycled handles. A resolve already in flight cannot populate a new
    // request, including one that happens to have the same entity id after a change of world.
    std::atomic<KilnHandle> through_{0};
    std::atomic<KilnEntity> opening_{0};

public:
    // Cover the interval between opening the ECS ref and registering its handle, including a first request.
    struct Opening {
        Subjects& subjects;
        Opening(Subjects& s, KilnEntity id) : subjects(s) { subjects.opening_.store(id); }
        ~Opening() { subjects.opening_.store(0); }
    };
    bool watching() const { return opening_.load() || through(); }
    void add(KilnHandle h, const KilnObjectRef& ref, const TemplateIdentity& tmpl) {
        std::lock_guard lock(mu_);
        // An invalidated subject stays in the mailbox until Core ends the handle. Erasing it early would
        // turn it into a local-player preview.
        entries_[h] = Entry{opening_.load() == ref.entity ? ref : KilnObjectRef{}, tmpl};
        through_.store(h, std::memory_order_release);
    }
    // Zero means the event was unreadable and could have referred to any client subject.
    void invalidate(KilnEntity id) {
        std::lock_guard lock(mu_);
        if (!id || id == opening_.load()) opening_.store(0);
        for (auto& [h, e] : entries_)
            if (!id || e.ref.entity == id) e.ref = {};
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
    size_t count() const { return entries_.size(); } // g_preview_mu protects membership
    KilnHandle through() const { return through_.load(std::memory_order_acquire); }
    // Recheck after ECS/resource reads. A concurrent retirement must win over a layout refresh.
    bool confirm(KilnHandle h, const KilnObjectRef& ref, const ModelState* models, bool& reset) {
        std::lock_guard lock(mu_);
        auto it = entries_.find(h);
        if (it == entries_.end() || it->second.ref.entity != ref.entity) return false;
        it->second.ref = ref;
        if (models) {
            reset = it->second.models.needs_reset(*models);
            it->second.models = *models;
        }
        return true;
    }
    bool wanted(KilnHandle through, KilnEntity id) {
        std::lock_guard lock(mu_);
        for (const auto& [h, e] : entries_)
            if (h <= through && e.ref.entity == id) return true;
        return false;
    }
    void publish(KilnHandle through, KilnEntity id, const Inputs* copy) {
        std::lock_guard lock(mu_);
        for (auto& [h, e] : entries_) {
            if (h > through || e.ref.entity != id) continue;
            const auto previous = e.inputs.sequence;
            e.inputs = copy ? *copy : Inputs{};
            if (copy) e.inputs.sequence = previous + 1;
            e.fresh = true;
        }
    }
    // False denotes a local request. A subject with no current inputs returns true with sequence zero.
    // An invalidated subject returns true with entity zero even if another resolve has already arrived.
    bool read(KilnHandle h, KilnObjectRef& ref, Inputs& out, TemplateIdentity& tmpl, bool advance_missed) {
        if (!through()) return false;
        std::lock_guard lock(mu_);
        auto it = entries_.find(h);
        if (it == entries_.end()) return false;
        auto& e = it->second;
        ref = e.ref;
        tmpl = e.tmpl;
        if (advance_missed) {
            // Allow two intervening record stages when presentation outpaces the equipment program.
            if (e.fresh) e.missed = 0;
            else if (e.missed < 3) ++e.missed;
            e.fresh = false;
        }
        out = e.missed < 3 ? e.inputs : Inputs{};
        return true;
    }
};
}  // namespace kpreview
