// SPDX-License-Identifier: MIT
// kiln.knowledge's joined-client journal reads (0.2.0-dev.33.17, kiln#329 for sdfox945's Embervale Minimap), game-free:
// the watch book behind local_watch / local_read / local_unwatch. A mod hands in a list of KilnKnowledgeQuery once; the
// client-world Post tick (local_journal.cpp) asks the client's own journal evaluator for each of them whenever the
// client's knowledge copy changes (its version) and publishes the states here. Readers on any thread copy them out.
//
// Rules (tests/local_journal_test.cpp):
//  - a watch holds 1 or more queries, each a valid KilnKnowledgeQuery (id not 0, KILN_KNOW_CMP_*, KILN_KNOW_Q_*); an
//    owner may hold any number of watches and the book any number of queries (an older kiln.knowledge refused past
//    kMaxQueries per watch, kMaxWatchesPerOwner per owner and kMaxQueriesTotal in all; nothing refuses there now);
//  - states are UNKNOWN until a full pass of the watch over one knowledge version ran; a pass is published whole, never
//    half: a reader sees either the previous pass or the new one;
//  - revision moves when a published state changes (the first pass included), and when states go back to UNKNOWN (the
//    client world went away or changed);
//  - a client world is its address, its knowledge and its session (KilnWorldEvent.session of its STARTED): a new world
//    at the old address with the old version number is read again; its STOPPING (world_stopped) makes every watch
//    NO_WORLD at once, since the client step does not run in the main menu;
//  - a pass runs when the watch is new or the knowledge version (or the client world) changed since its last pass;
//  - a step asks the game at most kBudget times, all watches together (the protection of the game's frame). A watch
//    bigger than that is read in slices over several steps: the slices wait in the watch until the pass is complete
//    and are then published at once. A slice belongs to one pass: when the version, the world, its session or the
//    book's availability changes, or the watch is removed, its owner unloads or a fault ends the book, what was read
//    is dropped and a later pass starts from the first query, so a published pass never mixes versions or worlds;
//  - watches take turns for the budget: the one that waited longest since its last evaluation goes first (ties by
//    id); one that does not fit what is left of a step is passed over and keeps its place for the next step, a pass in
//    flight takes what is left, and a big pass starts with a whole step. No watch, big or small, new or old, can keep
//    another from being read;
//  - the game is called outside the book's lock: a watch removed meanwhile, or forgotten (epoch), drops the result; a
//    step entered again from inside the evaluator does nothing;
//  - a fault of the evaluator or the version getter turns the whole book off for the process (status OFF, why
//    FAULTED): nothing calls the game again (faulted() is the client step's first check);
//  - removing an owner's watches (unload) and removing a watch are idempotent; an unloaded owner cannot add again;
//  - nothing throws out of the book (it sits behind the C ABI): add answers KILN_ERR_INTERNAL when the copy cannot be
//    allocated, and a step that cannot allocate its work list publishes nothing (the next step tries again).
#pragma once
#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <exception>
#include <map>
#include <memory>
#include <mutex>
#include <unordered_set>
#include <vector>

#include "kiln_knowledge.h"

namespace kiln::knowledge::local {

// Former refusals, kept with their values for the tests that show they are gone. kMaxQueries is the number
// LocalJournal.MaxQueries (C#) still names: once the most queries a watch held, still the per-step budget below.
inline constexpr uint32_t kMaxQueries = 4096;          // a watch (no longer a limit)
inline constexpr uint32_t kMaxWatchesPerOwner = 64;    // an owner (no longer a limit)
inline constexpr uint32_t kMaxQueriesTotal = 65536;    // the book (no longer a limit)
inline constexpr uint32_t kBudget = 4096;              // evaluations per client step, all watches together (kept)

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
        if (!queries || count == 0 || mode > KILN_KNOW_MODE_PERSONAL) return KILN_ERR_INVALID_ARGUMENT;
        for (uint32_t i = 0; i < count; ++i)
            if (!valid(queries[i])) return KILN_ERR_INVALID_ARGUMENT;
        std::shared_ptr<Watch> w;
        try {
            w = std::make_shared<Watch>();
            w->queries = std::make_shared<const std::vector<KilnKnowledgeQuery>>(queries, queries + count);
            w->states.assign(count, static_cast<uint8_t>(KILN_KNOW_LOCAL_UNKNOWN));
            // a pass bigger than one step is read in slices; they wait here (allocated once, reused by every pass)
            if (count > kBudget) w->pending.assign(count, static_cast<uint8_t>(KILN_KNOW_LOCAL_UNKNOWN));
        } catch (const std::exception&) {
            return KILN_ERR_INTERNAL;  // out of memory: never unwind through the C ABI; nothing is held
        }
        w->owner = owner;
        w->mode = mode;
        std::lock_guard lk(mu_);
        if (owner && gone_.count(owner)) return KILN_ERR_REVOKED;
        if (why_off_ == KILN_KNOW_LOCAL_WHY_FAULTED) return KILN_ERR_UNAVAILABLE;
        w->id = next_id_ + 1;
        w->turn = clock_;  // behind every watch that has waited since an earlier step
        try {
            watches_.emplace(w->id, w);
        } catch (const std::exception&) {
            return KILN_ERR_INTERNAL;
        }
        next_id_ = w->id;
        live_.store(watches_.size(), std::memory_order_release);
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
        watches_.erase(it);
        live_.store(watches_.size(), std::memory_order_release);
        return KILN_OK;
    }

    // The owner unloads: its watches end, and a later add() for it is REVOKED (owners are never reused).
    size_t drop_owner(KilnOwner owner) {
        std::lock_guard lk(mu_);
        if (owner) {
            try {
                gone_.insert(owner);
            } catch (const std::exception&) {
                // out of memory: not remembered here; the core's own owner check (knowledge.cpp t_local_watch) still
                // refuses a retired owner, and its watches end below either way
            }
        }
        size_t n = 0;
        for (auto it = watches_.begin(); it != watches_.end();) {
            if (it->second->owner == owner) {
                it = watches_.erase(it);
                ++n;
            } else {
                ++it;
            }
        }
        live_.store(watches_.size(), std::memory_order_release);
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

    // One client step. eval is called outside the lock, at most kBudget times. Never throws (the client tick is a C
    // callback); a step entered again while one runs (from inside eval) returns at once.
    void step(const Frame& f, Eval eval, void* user) {
        if (stepping_.exchange(true, std::memory_order_acq_rel)) return;
        struct Done {
            std::atomic<bool>& stepping;
            ~Done() { stepping.store(false, std::memory_order_release); }
        } done{stepping_};
        try {
            run(f, eval, user);
        } catch (const std::exception&) {
            // out of memory for this step's work list: nothing of it was published; the next step tries again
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
        std::vector<uint8_t> states;  // the last whole pass (all UNKNOWN before one): what readers copy
        uint64_t revision = 0;
        uint32_t read_version = 0;
        uint32_t passes = 0;  // full passes since the last forget
        // a pass read in slices (only a watch with more than kBudget queries): the slices land in pending until the
        // pass is whole, then pending and states trade places
        std::vector<uint8_t> pending;
        uint32_t done = 0;          // queries of the pass in flight read so far (0: none in flight)
        uint32_t pass_version = 0;  // the knowledge version the pass in flight reads
        bool pass_changed = false;  // a slice of the pass in flight differs from the published states
        uint64_t epoch = 0;         // moves whenever what was read is dropped: a slice read before that is not used
        uint64_t turn = 0;          // the step it last got evaluations in (or the step before it was added)
    };

    struct Job {
        std::shared_ptr<Watch> w;  // keeps the watch and its queries alive while the game is asked, removed or not
        std::shared_ptr<const std::vector<KilnKnowledgeQuery>> queries;
        uint32_t mode;
        uint32_t start;  // the first query of this slice
        uint32_t count;  // how many queries this slice asks
        uint64_t epoch;
    };

    void run(const Frame& f, Eval eval, void* user) {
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
            // the watches with work, the one that waited longest first (allocations first: nothing changes before)
            std::vector<const std::shared_ptr<Watch>*> order;
            order.reserve(watches_.size());
            for (const auto& [id, w] : watches_) {
                if (w->done && w->pass_version != f.version) drop_pass(*w);  // the version moved under the pass
                if (w->done || !w->passes || w->read_version != f.version) order.push_back(&w);
            }
            if (order.empty()) return;
            const auto first = [](const std::shared_ptr<Watch>* a, const std::shared_ptr<Watch>* b) {
                return (*a)->turn != (*b)->turn ? (*a)->turn < (*b)->turn : (*a)->id < (*b)->id;
            };
            // a step serves at most kBudget watches: put those first in order without sorting every waiting watch
            // (linear in the watches, as the scan above); the rest is sorted only if passed-over ones leave budget
            const size_t k = std::min<size_t>(order.size(), kBudget);
            std::nth_element(order.begin(), order.begin() + (k - 1), order.end(), first);
            std::sort(order.begin(), order.begin() + k, first);
            jobs.reserve(k);  // every job takes at least one evaluation
            const uint64_t now = ++clock_;
            uint32_t left = kBudget;
            for (size_t i = 0; i < order.size() && left; ++i) {
                if (i == k) std::sort(order.begin() + k, order.end(), first);
                const std::shared_ptr<Watch>* p = order[i];
                Watch& w = **p;
                const uint32_t need = static_cast<uint32_t>(w.queries->size()) - w.done;
                uint32_t take = need;
                if (need > left) {
                    // a pass in flight goes on with what is left; a pass too big for any step starts with a whole
                    // one; anything else waits for the next step, first in line (its turn is not taken)
                    if (!w.done && left < kBudget) continue;
                    take = left;
                }
                jobs.push_back(Job{*p, w.queries, w.mode, w.done, take, w.epoch});
                w.turn = now;
                left -= take;
            }
        }
        uint8_t out[kBudget];
        for (const Job& j : jobs) {
            for (uint32_t i = 0; i < j.count; ++i) {
                const uint8_t s = eval(f.knowledge, (*j.queries)[j.start + i], j.mode, user);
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
            commit(j, f, out);
        }
    }

    // A slice's answers, under the lock. Dropped when the watch went, its pass was dropped or restarted meanwhile
    // (epoch, done), or the world or the book's availability changed: nothing read before that is ever published.
    void commit(const Job& j, const Frame& f, const uint8_t* out) {
        const auto it = watches_.find(j.w->id);
        if (it == watches_.end() || it->second != j.w) return;
        if (why_off_ != KILN_KNOW_LOCAL_WHY_NONE || !there_ || world_ != f.world || knowledge_ != f.knowledge ||
            session_ != f.session)
            return;
        Watch& w = *j.w;
        if (w.epoch != j.epoch || w.done != j.start) return;
        const uint32_t count = static_cast<uint32_t>(w.states.size());
        if (j.start == 0 && j.count == count) {  // a whole pass in one step
            if (!w.passes || std::memcmp(w.states.data(), out, count) != 0) ++w.revision;
            std::memcpy(w.states.data(), out, count);
            published(w, f.version);
            return;
        }
        if (w.pending.size() != count || (j.start && w.pass_version != f.version)) {
            drop_pass(w);  // never: run() slices only watches bigger than a step, and drops a pass whose version moved
            return;
        }
        if (j.start == 0) {
            w.pass_version = f.version;
            w.pass_changed = false;
        }
        w.pass_changed |= std::memcmp(w.states.data() + j.start, out, j.count) != 0;
        std::memcpy(w.pending.data() + j.start, out, j.count);
        w.done += j.count;
        if (w.done < count) return;
        if (!w.passes || w.pass_changed) ++w.revision;
        w.states.swap(w.pending);
        w.done = 0;
        published(w, f.version);
    }

    static void published(Watch& w, uint32_t version) {
        w.read_version = version;
        ++w.passes;
    }

    // What was read of the pass in flight is not used: a later pass starts from its first query.
    static void drop_pass(Watch& w) {
        w.done = 0;
        w.pass_changed = false;
        ++w.epoch;
    }

    void forget(Watch& w) {
        bool known = false;
        for (uint8_t s : w.states) known |= s != KILN_KNOW_LOCAL_UNKNOWN;
        if (known) ++w.revision;
        std::fill(w.states.begin(), w.states.end(), static_cast<uint8_t>(KILN_KNOW_LOCAL_UNKNOWN));
        w.passes = 0;
        w.read_version = 0;
        drop_pass(w);
    }

    uint32_t status_locked(const Watch& w) const {
        if (why_off_ != KILN_KNOW_LOCAL_WHY_NONE) return KILN_KNOW_LOCAL_OFF;
        if (!world_) return KILN_KNOW_LOCAL_NO_WORLD;
        if (!there_ || !w.passes) return KILN_KNOW_LOCAL_READING;
        return KILN_KNOW_LOCAL_READY;
    }

    mutable std::mutex mu_;
    std::map<uint64_t, std::shared_ptr<Watch>> watches_;  // by id
    std::unordered_set<KilnOwner> gone_;
    std::atomic<size_t> live_{0};
    std::atomic<bool> faulted_{false};
    std::atomic<bool> stepping_{false};
    uint64_t next_id_ = 0;
    uint64_t clock_ = 0;  // client steps that had work: the turns
    uint32_t why_off_ = KILN_KNOW_LOCAL_WHY_NONE;
    uintptr_t world_ = 0, knowledge_ = 0;
    uint32_t session_ = 0;
    bool there_ = false;
};

}  // namespace kiln::knowledge::local
