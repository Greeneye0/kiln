// SPDX-License-Identifier: MIT
// kiln.knowledge's joined-client journal reads (0.2.0-dev.33.18, kiln#329 for sdfox945's Embervale Minimap), game-free:
// the watch book behind local_watch / local_read / local_unwatch. A mod hands in a list of KilnKnowledgeQuery once; the
// client-world Post tick (local_journal.cpp) asks the client's own journal evaluator for each of them whenever the
// client's knowledge copy changes (its version) and publishes the states here. Readers on any thread copy them out.
//
// Rules (tests/local_journal_test.cpp):
//  - a watch holds 1..kMaxQueries queries, each a valid KilnKnowledgeQuery (id not 0, KILN_KNOW_CMP_*, KILN_KNOW_Q_*);
//    an owner holds at most kMaxWatchesPerOwner watches, the book kMaxQueriesTotal queries;
//  - states are UNKNOWN until a full pass of the watch over one knowledge version ran; a pass is published whole, never
//    half: a reader sees either the previous pass or the new one;
//  - revision moves when a published state changes (the first pass included), and when states go back to UNKNOWN (the
//    client world went away or changed);
//  - a client world is its address, its knowledge and its session (KilnWorldEvent.session of its STARTED): a new world
//    at the old address with the old version number is read again; its STOPPING (world_stopped) makes every watch
//    NO_WORLD at once, since the client step does not run in the main menu;
//  - a pass runs when the watch is new or the knowledge version (or the client world) changed since its last pass;
//    watches take turns for the step's budget (round robin by id), so a big watch cannot starve the others;
//  - the game is called outside the book's lock: a watch removed meanwhile drops the result (generation check);
//  - a fault of the evaluator or the version getter turns the whole book off for the process (status OFF, why
//    FAULTED): nothing calls the game again (faulted() is the client step's first check);
//  - removing an owner's watches (unload) and removing a watch are idempotent; an unloaded owner cannot add again.
#pragma once
#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include <unordered_set>
#include <vector>

#include "kiln_knowledge.h"

namespace kiln::knowledge::local {

inline constexpr uint32_t kMaxQueries = 4096;          // per watch
inline constexpr uint32_t kMaxWatchesPerOwner = 64;
inline constexpr uint32_t kMaxQueriesTotal = 65536;    // the book
inline constexpr uint32_t kBudget = 4096;              // evaluations per client step (a whole watch always fits)

// What the tick saw this step.
struct Frame {
    uint32_t why_off = KILN_KNOW_LOCAL_WHY_NONE;  // not NONE: the book is off for this reason
    uintptr_t world = 0;                          // the client world (0: menu, loading)
    uintptr_t knowledge = 0;                      // its G38Knowledge (0: not there yet)
    uint32_t session = 0;                         // its KilnWorldEvent.session (STARTED), 0 when not heard
    bool version_ok = false;                      // the version getter answered
    uint32_t version = 0;                         // the copy's version
};

// One evaluation: KILN_KNOW_LOCAL_UNKNOWN / UNMET / MET, or kFault when the game faulted.
// kiln-game-value: not a game value: Kiln's own mark in its per-query state bytes (the KILN_KNOW_LOCAL_* values are 0-2)
inline constexpr uint8_t kFault = 0xff;

class Book {
public:
    using Eval = uint8_t (*)(uintptr_t knowledge, const KilnKnowledgeQuery& q, uint32_t mode, void* user);

    KilnResult add(KilnOwner owner, const KilnKnowledgeQuery* queries, uint32_t count, uint32_t mode, uint64_t* out_id) {
        if (!out_id) return KILN_ERR_INVALID_ARGUMENT;
        *out_id = 0;
        if (!queries || count == 0 || count > kMaxQueries || mode > KILN_KNOW_MODE_PERSONAL)
            return KILN_ERR_INVALID_ARGUMENT;
        for (uint32_t i = 0; i < count; ++i)
            if (!valid(queries[i])) return KILN_ERR_INVALID_ARGUMENT;
        auto w = std::make_shared<Watch>();
        w->owner = owner;
        w->mode = mode;
        w->queries = std::make_shared<const std::vector<KilnKnowledgeQuery>>(queries, queries + count);
        w->states.assign(count, static_cast<uint8_t>(KILN_KNOW_LOCAL_UNKNOWN));
        std::lock_guard lk(mu_);
        if (owner && gone_.count(owner)) return KILN_ERR_REVOKED;
        if (why_off_ == KILN_KNOW_LOCAL_WHY_FAULTED) return KILN_ERR_UNAVAILABLE;
        uint32_t mine = 0;
        for (const auto& [id, x] : watches_) mine += x->owner == owner ? 1u : 0u;
        if (mine >= kMaxWatchesPerOwner || total_ + count > kMaxQueriesTotal) return KILN_ERR_BUFFER_TOO_SMALL;
        w->id = ++next_id_;
        total_ += count;
        watches_.emplace(w->id, w);
        live_.store(static_cast<uint32_t>(watches_.size()), std::memory_order_release);
        *out_id = w->id;
        return KILN_OK;
    }

    // states may be null with cap 0 (the info only). BUFFER_TOO_SMALL: cap < count, the first cap were written.
    KilnResult read(uint64_t id, uint8_t* states, uint32_t cap, KilnKnowledgeLocalInfo* out) const {
        if (!out || out->size < sizeof(KilnKnowledgeLocalInfo) || (!states && cap)) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lk(mu_);
        const auto it = watches_.find(id);
        if (it == watches_.end()) return KILN_ERR_NOT_FOUND;
        const Watch& w = *it->second;
        const uint32_t count = static_cast<uint32_t>(w.states.size());
        const uint32_t n = cap < count ? cap : count;
        if (n) std::memcpy(states, w.states.data(), n);
        const uint32_t size = out->size;
        std::memset(out, 0, sizeof(KilnKnowledgeLocalInfo));
        out->size = size;
        out->status = status_locked(w);
        out->why = why_off_;
        out->count = count;
        out->mode = w.mode;
        out->revision = w.revision;
        out->knowledge_version = w.read_version;
        out->passes = w.passes;
        return cap < count && cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
    }

    KilnResult remove(uint64_t id) {
        std::lock_guard lk(mu_);
        const auto it = watches_.find(id);
        if (it == watches_.end()) return KILN_ERR_NOT_FOUND;
        total_ -= static_cast<uint32_t>(it->second->states.size());
        watches_.erase(it);
        live_.store(static_cast<uint32_t>(watches_.size()), std::memory_order_release);
        return KILN_OK;
    }

    // The owner unloads: its watches end, and a later add() for it is REVOKED (owners are never reused).
    uint32_t drop_owner(KilnOwner owner) {
        std::lock_guard lk(mu_);
        if (owner) gone_.insert(owner);
        uint32_t n = 0;
        for (auto it = watches_.begin(); it != watches_.end();) {
            if (it->second->owner == owner) {
                total_ -= static_cast<uint32_t>(it->second->states.size());
                it = watches_.erase(it);
                ++n;
            } else {
                ++it;
            }
        }
        live_.store(static_cast<uint32_t>(watches_.size()), std::memory_order_release);
        return n;
    }

    bool idle() const { return live_.load(std::memory_order_acquire) == 0; }

    // The evaluator or the version getter faulted: the client step calls nothing of the game any more.
    bool faulted() const { return faulted_.load(std::memory_order_acquire); }

    // The client world is being destroyed (its STOPPING): every watch reads NO_WORLD with UNKNOWN states now, as the
    // client step does not run in the main menu to see it go. Any thread.
    void world_stopped() {
        std::lock_guard lk(mu_);
        world_ = knowledge_ = 0;
        session_ = 0;
        if (there_)
            for (auto& [id, w] : watches_) forget(*w);
        there_ = false;
    }

    // A permanent reason (not a client, the build lacks the symbols, the query layout did not read): every watch reads
    // OFF with it. Not for FAULTED (step() sets that itself).
    void set_off(uint32_t why) {
        std::lock_guard lk(mu_);
        if (why_off_ != KILN_KNOW_LOCAL_WHY_FAULTED) why_off_ = why;
    }

    // One client step. eval is called outside the lock, at most kBudget times (whole watches).
    void step(const Frame& f, Eval eval, void* user) {
        struct Job {
            std::shared_ptr<Watch> w;
            std::shared_ptr<const std::vector<KilnKnowledgeQuery>> queries;
            uint32_t mode;
        };
        std::vector<Job> jobs;
        {
            std::lock_guard lk(mu_);
            if (why_off_ == KILN_KNOW_LOCAL_WHY_FAULTED) return;
            if (f.why_off != KILN_KNOW_LOCAL_WHY_NONE) {
                why_off_ = f.why_off;
                if (f.why_off == KILN_KNOW_LOCAL_WHY_FAULTED) faulted_.store(true, std::memory_order_release);
            }
            const bool there = why_off_ == KILN_KNOW_LOCAL_WHY_NONE && f.world && f.knowledge && f.version_ok;
            if (f.world != world_ || f.knowledge != knowledge_ || f.session != session_ || (there_ && !there)) {
                // another world (or none): what was read belongs to the old one. Only on a change: while nothing is
                // there every state is UNKNOWN already (there_ false: nothing was published since the last forget).
                world_ = f.world;
                knowledge_ = f.knowledge;
                session_ = f.session;
                for (auto& [id, w] : watches_) forget(*w);
            }
            there_ = there;
            if (!there || watches_.empty()) return;
            // round robin: start after the watch the last step scheduled last, once around
            uint32_t budget = kBudget;
            auto it = watches_.upper_bound(cursor_);
            for (size_t seen = 0; seen < watches_.size(); ++seen, ++it) {
                if (it == watches_.end()) it = watches_.begin();
                const std::shared_ptr<Watch>& w = it->second;
                if (w->passes && w->read_version == f.version) continue;
                const uint32_t n = static_cast<uint32_t>(w->queries->size());
                if (n > budget) break;
                budget -= n;
                jobs.push_back(Job{w, w->queries, w->mode});
                cursor_ = w->id;
            }
        }
        std::vector<uint8_t> out;
        for (Job& j : jobs) {
            out.assign(j.queries->size(), static_cast<uint8_t>(KILN_KNOW_LOCAL_UNKNOWN));
            for (size_t i = 0; i < out.size(); ++i) {
                const uint8_t s = eval(f.knowledge, (*j.queries)[i], j.mode, user);
                if (s == kFault) {
                    std::lock_guard lk(mu_);
                    why_off_ = KILN_KNOW_LOCAL_WHY_FAULTED;
                    faulted_.store(true, std::memory_order_release);
                    for (auto& [id, w] : watches_) forget(*w);
                    return;
                }
                out[i] = s <= KILN_KNOW_LOCAL_MET ? s : static_cast<uint8_t>(KILN_KNOW_LOCAL_UNKNOWN);
            }
            std::lock_guard lk(mu_);
            if (watches_.find(j.w->id) == watches_.end() || world_ != f.world || knowledge_ != f.knowledge ||
                session_ != f.session || !there_)
                continue;
            Watch& w = *j.w;
            if (!w.passes || w.states != out) ++w.revision;
            w.states.swap(out);
            w.read_version = f.version;
            ++w.passes;
        }
    }

    static bool valid(const KilnKnowledgeQuery& q) {
        return q.id != 0 && q.compare <= KILN_KNOW_CMP_EQUALS && q.type <= KILN_KNOW_Q_FLAG;
    }

private:
    struct Watch {
        uint64_t id = 0;
        KilnOwner owner = 0;
        uint32_t mode = 0;
        std::shared_ptr<const std::vector<KilnKnowledgeQuery>> queries;
        std::vector<uint8_t> states;
        uint64_t revision = 0;
        uint32_t read_version = 0;
        uint32_t passes = 0;  // full passes since the last forget
    };

    void forget(Watch& w) {
        bool known = false;
        for (uint8_t s : w.states) known |= s != KILN_KNOW_LOCAL_UNKNOWN;
        if (known) ++w.revision;
        std::fill(w.states.begin(), w.states.end(), static_cast<uint8_t>(KILN_KNOW_LOCAL_UNKNOWN));
        w.passes = 0;
        w.read_version = 0;
    }

    uint32_t status_locked(const Watch& w) const {
        if (why_off_ != KILN_KNOW_LOCAL_WHY_NONE) return KILN_KNOW_LOCAL_OFF;
        if (!world_) return KILN_KNOW_LOCAL_NO_WORLD;
        if (!there_ || !w.passes) return KILN_KNOW_LOCAL_READING;
        return KILN_KNOW_LOCAL_READY;
    }

    mutable std::mutex mu_;
    std::map<uint64_t, std::shared_ptr<Watch>> watches_;  // by id: the order the step's round robin goes in
    std::unordered_set<KilnOwner> gone_;
    std::atomic<uint32_t> live_{0};
    std::atomic<bool> faulted_{false};
    uint64_t next_id_ = 0;
    uint64_t cursor_ = 0;  // the watch the last step scheduled last
    uint32_t total_ = 0;
    uint32_t why_off_ = KILN_KNOW_LOCAL_WHY_NONE;
    uintptr_t world_ = 0, knowledge_ = 0;
    uint32_t session_ = 0;
    bool there_ = false;
};

}  // namespace kiln::knowledge::local
