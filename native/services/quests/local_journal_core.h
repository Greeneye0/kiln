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
//  - waiting watches take turns. An interrupted watch can use longer turns to finish at a single version. A watch
//    that does not fit keeps its place. No sorting, allocation per idle step or full scans on a version change;
//  - the game is called outside the lock. A step entered again can invalidate this read but cannot spend another
//    budget. A stop or removal cancels outstanding queries. Recheck the client copy before committing any answers;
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
#include <list>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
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

    bool operator==(const Frame&) const = default;
};

// One evaluation: KILN_KNOW_LOCAL_UNKNOWN / UNMET / MET, or kFault when the game faulted.
// kiln-game-value: not a game value: Kiln's own mark in its per-query state bytes (the KILN_KNOW_LOCAL_* values are 0-2)
inline constexpr uint8_t kFault = 0xff;

class Book {
public:
    using Eval = uint8_t (*)(uintptr_t knowledge, const KilnKnowledgeQuery& q, uint32_t mode, void* user);

    using Sample = Frame (*)(void* user);
    using OwnerCheck = KilnResult (*)(KilnOwner owner);

    KilnResult add(KilnOwner owner, const KilnKnowledgeQuery* queries, uint32_t count, uint32_t mode, uint64_t* out_id,
                   OwnerCheck check_owner = nullptr) {
        if (!out_id) return KILN_ERR_INVALID_ARGUMENT;
        *out_id = 0;
        if (!queries || count == 0 || mode > KILN_KNOW_MODE_PERSONAL) return KILN_ERR_INVALID_ARGUMENT;
        // The caller supplies a readable array. Check representability before indexing or forming the end pointer.
        static_assert(PTRDIFF_MAX / sizeof(KilnKnowledgeQuery) >= UINT32_MAX);
        for (uint32_t i = 0; i < count; ++i)
            if (!valid(queries[i])) return KILN_ERR_INVALID_ARGUMENT;
        try {
            auto w = std::make_shared<Watch>();
            w->owner = owner;
            w->mode = mode;
            w->queries.assign(queries, queries + count);
            w->states.resize(count);
            if (count > kBudget) w->pending.resize(count);
            std::lock_guard lk(mu_);
            if (owner && gone_ && gone_->count(owner)) return KILN_ERR_REVOKED;
            if (owner && recheck_owners_) {
                // A retirement raced the pre-check in t_local_watch and we could not save its owner. Check the
                // registry under the same lock as drop_owner, even for the first watch of an owner.
                if (!check_owner) return KILN_ERR_INTERNAL;
                if (const auto rc = check_owner(owner); rc != KILN_OK) return rc;
            }
            if (why_off_ == KILN_KNOW_LOCAL_WHY_FAULTED) return KILN_ERR_UNAVAILABLE;
            if (next_id_ == UINT64_MAX) return KILN_ERR_INTERNAL;  // never wrap to the disposed handle or reuse an id
            w->id = next_id_ + 1;
            if (!index_) index_.emplace();
            auto& ix = *index_;
            auto pos = ix.turns.insert(ix.ready, w);
            try {
                ix.by_id.emplace(w->id, pos);
                w->first_turn = ix.first_turns.insert(ix.first_turns.end(), pos);
            } catch (...) {
                ix.by_id.erase(w->id);
                ix.turns.erase(pos);
                throw;
            }
            next_id_ = w->id;
            live_.store(ix.turns.size(), std::memory_order_release);
            *out_id = w->id;
            return KILN_OK;
        } catch (...) {
            return KILN_ERR_INTERNAL;
        }
    }

    // states may be null with cap 0 (the info only). BUFFER_TOO_SMALL: cap < count, the first cap were written.
    KilnResult read(uint64_t id, uint8_t* states, uint32_t cap, KilnKnowledgeLocalInfo* out) const {
        if (!out || out->size < sizeof(KilnKnowledgeLocalInfo) || (!states && cap)) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lk(mu_);
        if (!index_) return KILN_ERR_NOT_FOUND;
        const auto it = index_->by_id.find(id);
        if (it == index_->by_id.end()) return KILN_ERR_NOT_FOUND;
        Watch& w = **it->second;
        sync_world(w);
        const uint32_t count = static_cast<uint32_t>(w.states.size());
        const uint32_t n = cap < count ? cap : count;
        if (n) {
            if (w.passes) std::memcpy(states, w.states.data(), n);
            else std::memset(states, KILN_KNOW_LOCAL_UNKNOWN, n);
        }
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
        if (!index_) return KILN_ERR_NOT_FOUND;
        auto it = index_->by_id.find(id);
        if (it == index_->by_id.end()) return KILN_ERR_NOT_FOUND;
        index_->erase(it);
        live_.store(index_->turns.size(), std::memory_order_release);
        return KILN_OK;
    }

    size_t drop_owner(KilnOwner owner) {
        std::lock_guard lk(mu_);
        if (owner) {
            try {
                if (!gone_) gone_.emplace();
                gone_->insert(owner);
            } catch (...) {
                recheck_owners_ = true;
            }
        }
        if (!index_) return 0;
        const size_t before = index_->turns.size();
        for (auto it = index_->by_id.begin(); it != index_->by_id.end();) {
            if ((**it->second).owner == owner) index_->erase(it++);
            else ++it;
        }
        live_.store(index_->turns.size(), std::memory_order_release);
        return before - index_->turns.size();
    }

    bool idle() const { return live_.load(std::memory_order_acquire) == 0; }
    bool faulted() const { return faulted_.load(std::memory_order_acquire); }

    // Lifecycle notifications may arrive between sampling the world and entering step, or inside an evaluation.
    // Remember a stopped session even after forgetting the world, so a late Post cannot bring it back.
    void world_started(uint32_t session) {
        std::lock_guard lk(mu_);
        if (!session || session <= lifecycle_session_) return;
        lifecycle_session_ = session;
        stopped_ = false;
        reset_world();
    }

    void world_stopped(uint32_t session = 0) {
        std::lock_guard lk(mu_);
        if (session && session < lifecycle_session_) return;
        if (stopped_ && (!session || session == lifecycle_session_)) return;
        if (session) lifecycle_session_ = session;
        stopped_ = true;
        stopped_session_ = session ? session : frame_.session;
        reset_world();
    }

    bool client_session(uint32_t& session) const {
        std::lock_guard lk(mu_);
        session = lifecycle_session_;
        return !stopped_ && why_off_ == KILN_KNOW_LOCAL_WHY_NONE;
    }

    // A read in the menu may be the first indication of a missed stop. Poll the core
    // outside the lock. A slow reader cannot clear a newer Post's observation with an old sample.
    void refresh_session(Frame (*poll)() noexcept) {
        const auto epoch = pass_epoch_.load();
        const auto now = poll();
        std::lock_guard lk(mu_);
        if (epoch == pass_epoch_.load() && frame_.world &&
            (frame_.world != now.world || frame_.session != now.session)) reset_world();
    }

    void set_off(uint32_t why) {
        std::lock_guard lk(mu_);
        off_locked(why);
    }

    void post(Sample sample, Eval eval, void* user) {
        if (!idle() && !faulted()) run(nullptr, eval, user, sample);
    }

    // Without a getter, the supplied frame itself is the source for the second sample.
    void step(const Frame& source, Eval eval, void* user, Sample sample = nullptr) {
        run(&source, eval, user, sample);
    }

    static bool valid(const KilnKnowledgeQuery& q) {
        return q.id != 0 && q.compare <= KILN_KNOW_CMP_EQUALS && q.type <= KILN_KNOW_Q_FLAG;
    }

private:
    // Share one guard from the initial getter through publication. An already sampled nested frame can
    // invalidate this read, but neither entry point can call back into the game or spend another budget.
    void run(const Frame* source, Eval eval, void* user, Sample sample) {
        if (stepping_.exchange(true, std::memory_order_acq_rel)) {
            if (source) {
                std::lock_guard lk(mu_);
                observe(*source);
            }
            return;
        }
        struct Done {
            std::atomic<bool>& stepping;
            ~Done() { stepping.store(false, std::memory_order_release); }
        } done{stepping_};
        const uint64_t before_sample = pass_epoch_.load();
        Frame f;
        try {
            f = source ? *source : sample(user);
        } catch (...) {
            set_off(KILN_KNOW_LOCAL_WHY_FAULTED);
            return;
        }
        std::vector<Job> jobs;
        uint64_t epoch;
        try {
            std::lock_guard lk(mu_);
            // A nested observation or lifecycle change during the initial getter takes precedence over
            // its stale return value. A fault reported by the getter still turns the book off.
            if (before_sample != pass_epoch_.load() && f.why_off == KILN_KNOW_LOCAL_WHY_NONE && f != frame_) return;
            if (!observe(f) || !index_ || index_->turns.begin() == index_->ready) return;
            epoch = pass_epoch_.load();
            plan(jobs, epoch);
        } catch (...) {
            return;  // unable to allocate the job list; leave the queue intact for the next step
        }
        try {
            uint8_t out[kBudget];
            for (const Job& j : jobs) {
                for (uint32_t i = 0; i < j.count; ++i) {
                    if (pass_epoch_.load(std::memory_order_acquire) != epoch) return;
                    if (j.w->removed.load(std::memory_order_acquire)) break;
                    const auto s = eval(f.knowledge, j.w->queries[j.start + i], j.w->mode, user);
                    if (s == kFault) {
                        set_off(KILN_KNOW_LOCAL_WHY_FAULTED);
                        return;
                    }
                    out[j.offset + i] = s <= KILN_KNOW_LOCAL_MET ? s : static_cast<uint8_t>(KILN_KNOW_LOCAL_UNKNOWN);
                }
            }
            if (pass_epoch_.load(std::memory_order_acquire) != epoch) return;
            const Frame after = sample ? sample(user) : *source;
            std::lock_guard lk(mu_);
            if (after.why_off == KILN_KNOW_LOCAL_WHY_FAULTED) off_locked(after.why_off);
            if (pass_epoch_.load() != epoch) return;
            if (!observe(after) || pass_epoch_.load() != epoch) return;
            continue_next_ = 0;
            if (steps_at_version_ != UINT32_MAX) ++steps_at_version_;
            for (const Job& j : jobs) {
                if (!j.w->removed.load()) commit(j, f.version, out + j.offset);
            }
        } catch (...) {
            // An exception in a callback is a fault, including a non-standard exception. Never unwind into C.
            set_off(KILN_KNOW_LOCAL_WHY_FAULTED);
        }
    }

    struct Watch;
    using Turns = std::list<std::shared_ptr<Watch>>;
    using FirstTurns = std::list<Turns::iterator>;

    struct Watch {
        uint64_t id = 0;
        FirstTurns::iterator first_turn;
        KilnOwner owner = 0;
        uint32_t mode = 0;
        std::atomic<bool> removed{false};
        std::vector<KilnKnowledgeQuery> queries;  // immutable after add; the job holds the watch until eval returns
        std::vector<uint8_t> states;
        uint64_t world_epoch = 0, revision = 0;
        uint32_t read_version = 0, passes = 0;
        bool known = false;  // at least one published answer was not UNKNOWN
        std::vector<uint8_t> pending;  // only for a watch read in slices; swaps with states on completion
        uint64_t pass_epoch = 0;
        uint32_t done = 0;
        uint32_t extra_steps = 0;  // scheduling credit only, independent of any world's answers
        uint32_t retries = 0, retries_used = 0;  // consecutive starts earned and spent after short versions
        bool pass_changed = false, pass_known = false;
    };

    // A queue of waiting watches followed by the ones already read at this version. List iterators survive
    // splice. Moving the boundary to end() makes everyone eligible again in constant time.
    struct Index {
        using ById = std::map<uint64_t, Turns::iterator>;
        Turns turns;
        Turns::iterator ready = turns.end();
        ById by_id;
        // A turn late in every version can be useless to a large watch. Keep a separate queue for the
        // first turn of each version. Taking that turn or completing a read goes to the back. Starting
        // a slice late in a version keeps the watch's place, even as other watches are added.
        FirstTurns first_turns;
        Turns::iterator leader = turns.end();  // unfinished watch given this version's first step
        size_t turns_left = 0;
        uint32_t longest = 0, previous_longest = 0;

        void restart() {
            ready = turns.end();
            if (!first_turns.empty()) turns.splice(turns.begin(), turns, first_turns.front());
        }

        // Remember the longest version in this rotation and the last. Count a run of retries
        // as one first turn. New arrivals cannot extend the rotation, so a run of short versions
        // ages out a longer one and infeasible watches stop receiving extra starts.
        void record_version(uint32_t steps, bool retry) {
            longest = std::max(longest, steps);
            if (retry) return;
            if (!turns_left || turns_left > turns.size()) turns_left = turns.size();
            if (turns_left && !--turns_left) {
                previous_longest = longest;
                longest = 0;
            }
        }

        void erase(ById::iterator it) {
            const auto pos = it->second;
            (*pos)->removed.store(true, std::memory_order_release);
            if (pos == ready) ++ready;
            if (pos == leader) leader = turns.end();
            first_turns.erase((*pos)->first_turn);
            turns.erase(pos);
            by_id.erase(it);
        }
    };

    struct Job {
        std::shared_ptr<Watch> w;
        uint32_t start, count, offset;
    };

    void reset_world() {
        frame_ = {};
        ++world_epoch_;
        invalidate_passes();
    }

    void invalidate_passes() {
        ++pass_epoch_;
        bool retry = false;
        if (index_ && index_->leader != index_->turns.end()) {
            auto& ix = *index_;
            auto& w = **ix.leader;
            // Credit the interrupted first turn here, before a read or world change can clear its slices.
            // Grow by one step at a time, only up to a duration that actually occurred. A shorter window
            // does not undo that progress. Never carry answers or a continuation across the boundary.
            const auto required = 1 + static_cast<uint32_t>(w.queries.size() - 1) / kBudget;
            if (w.extra_steps + 1 < std::min(required, steps_at_version_)) ++w.extra_steps;
            // Fixed rotation can put every usable version on another watch's turn. When we
            // have seen enough time for this read, let it try one more consecutive start each
            // time around the queue. Spend only the retries earned on earlier turns, then
            // yield even if the next version might have been long enough.
            if (steps_at_version_ < required && std::max(ix.longest, ix.previous_longest) >= required) {
                if (w.retries_used < w.retries) {
                    ++w.retries_used;
                    ix.first_turns.splice(ix.first_turns.begin(), ix.first_turns, w.first_turn);
                    retry = true;
                } else if (w.retries != UINT32_MAX) ++w.retries;
            }
            if (!retry) w.retries_used = 0;
            ix.leader = ix.turns.end();
        }
        if (index_ && steps_at_version_) index_->record_version(steps_at_version_, retry);
        steps_at_version_ = 0;
        continue_next_ = 0;
        if (index_) index_->restart();
    }

    void off_locked(uint32_t why) {
        if (why_off_ == KILN_KNOW_LOCAL_WHY_FAULTED) return;
        why_off_ = why;
        if (why == KILN_KNOW_LOCAL_WHY_FAULTED) faulted_.store(true, std::memory_order_release);
        reset_world();
    }

    bool observe(const Frame& f) {
        if (f.why_off != KILN_KNOW_LOCAL_WHY_NONE) off_locked(f.why_off);
        if (why_off_ != KILN_KNOW_LOCAL_WHY_NONE) return false;
        if (lifecycle_session_ && (stopped_ || f.session != lifecycle_session_)) return false;
        if (stopped_ && (!f.session || f.session == stopped_session_)) return false;
        stopped_ = false;
        if (frame_.world != f.world || frame_.knowledge != f.knowledge || frame_.session != f.session ||
            frame_.version_ok != f.version_ok) {
            reset_world();
        } else if (frame_.version != f.version) {
            // Even a return to the same numeric version after a change is a new read (the getter can wrap).
            invalidate_passes();
        }
        frame_ = f;
        return f.world && f.knowledge && f.version_ok;
    }

    // Invalidation is immediate, but no world transition scans or clears all query buffers on the tick thread.
    // Until another whole pass overwrites the buffer, read returns UNKNOWN for the requested prefix.
    void sync_world(Watch& w) const {
        if (w.world_epoch == world_epoch_) return;
        w.world_epoch = world_epoch_;
        if (w.known) ++w.revision;
        w.known = false;
        w.done = 0;
        w.passes = w.read_version = 0;
    }

    void plan(std::vector<Job>& jobs, uint64_t epoch) {
        // With two large watches and short stretches at one version, alternating slices can leave both
        // perpetually unfinished. Let one continue, but only within the same version. A version change always
        // cancels this preference. Index::restart decides who gets the first turn of the next version.
        uint32_t left = kBudget;
        if (continue_next_) {
            const auto it = index_->by_id.find(continue_next_);
            if (it != index_->by_id.end()) {
                const auto& w = *it->second;
                const uint32_t need = static_cast<uint32_t>(w->queries.size()) - w->done;
                const uint32_t take = std::min<uint32_t>(need, left);
                jobs.push_back({w, w->done, take, 0});
                left -= take;
            }
        }
        uint32_t skipped = 0;
        for (auto it = index_->turns.begin(); it != index_->ready && left; ++it) {
            Watch& w = **it;
            if (w.id == continue_next_) continue;
            sync_world(w);
            if (w.pass_epoch != epoch) {
                w.pass_epoch = epoch;
                w.done = 0;
            }
            const uint32_t need = static_cast<uint32_t>(w.queries.size()) - w.done;
            if (!w.done && left < kBudget && need > left) {
                // Bound the search for smaller work as well as the evaluations. Skipped watches keep
                // their turn. An in-flight pass can always use a partial slice.
                if (++skipped == kBudget) break;
                continue;
            }
            const uint32_t take = std::min<uint32_t>(need, left);
            jobs.push_back({*it, w.done, take, kBudget - left});
            left -= take;
        }
    }

    void commit(const Job& j, uint32_t version, const uint8_t* out) {
        Watch& w = *j.w;
        auto& ix = *index_;
        const auto pos = ix.by_id.find(w.id)->second;
        if (j.start == 0) w.pass_changed = w.pass_known = false;
        w.pass_changed |= std::memcmp(w.states.data() + j.start, out, j.count) != 0;
        w.pass_known |= std::any_of(out, out + j.count, [](uint8_t s) { return s != KILN_KNOW_LOCAL_UNKNOWN; });
        auto& dst = w.pending.empty() ? w.states : w.pending;
        std::memcpy(dst.data() + j.start, out, j.count);
        w.done += j.count;
        if ((steps_at_version_ == 1 && !j.offset) || w.done == w.states.size())
            ix.first_turns.splice(ix.first_turns.end(), ix.first_turns, w.first_turn);
        if (w.done < w.states.size()) {
            if (steps_at_version_ == 1 && !j.offset) ix.leader = pos;
            ix.turns.splice(ix.ready, ix.turns, pos);
            // A last slice can always finish on the next step. Otherwise rotate after this watch's turn.
            if (w.states.size() - w.done <= kBudget || w.done / kBudget <= w.extra_steps) continue_next_ = w.id;
            return;
        }
        if (pos == ix.leader) ix.leader = ix.turns.end();
        w.retries = w.retries_used = 0;
        if (!w.passes || w.pass_changed) ++w.revision;
        if (!w.pending.empty()) w.states.swap(w.pending);
        w.known = w.pass_known;
        w.done = 0;
        w.read_version = version;
        if (w.passes != UINT32_MAX) ++w.passes;  // zero means no complete read
        ix.turns.splice(ix.turns.end(), ix.turns, pos);
        if (ix.ready == ix.turns.end()) ix.ready = pos;
    }

    uint32_t status_locked(const Watch& w) const {
        if (why_off_ != KILN_KNOW_LOCAL_WHY_NONE) return KILN_KNOW_LOCAL_OFF;
        if (!frame_.world) return KILN_KNOW_LOCAL_NO_WORLD;
        if (!w.passes) return KILN_KNOW_LOCAL_READING;
        return KILN_KNOW_LOCAL_READY;
    }

    mutable std::mutex mu_;
    // Default container construction can allocate on Windows. Defer it to the guarded add/drop paths.
    std::optional<Index> index_;
    std::optional<std::unordered_set<KilnOwner>> gone_;
    bool recheck_owners_ = false;
    std::atomic<size_t> live_{0};
    std::atomic<bool> faulted_{false}, stepping_{false};
    std::atomic<uint64_t> pass_epoch_{1};
    uint64_t next_id_ = 0, world_epoch_ = 1, continue_next_ = 0;
    uint32_t steps_at_version_ = 0;
    uint32_t why_off_ = KILN_KNOW_LOCAL_WHY_NONE;
    uint32_t lifecycle_session_ = 0, stopped_session_ = 0;
    bool stopped_ = false;
    Frame frame_;
};

}  // namespace kiln::knowledge::local
