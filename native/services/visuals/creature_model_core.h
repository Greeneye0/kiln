// SPDX-License-Identifier: MIT
// Which model each changed creature is drawn with, and the change itself (kiln.visuals, creature_model.cpp): no game
// access here, tests/creature_model_test.cpp runs it.
//
// A creature with none of dynamic_render_model's five components is drawn once, by static_render_model, and the tap below
// never meets it: two stages on programs that run over it every step (visit) come to the same decisions, and make the
// swap with the game's own create and remove.
//
// The game's dynamic_render_model program has the creature's own model in two registers, and makes a render instance with
// it when the creature has none. For a creature with a row the tap puts the chosen model there. A creature that already
// has an instance with another model is sent through the game's own "model changed" branch, which removes the instance and
// comes back to the tap: old and new change places in one pass. That happens only once the new model is loaded (Kiln takes
// a reference on it, which starts the load, and gives it back when the new body holds its own). What is drawn is read from
// the instance, not remembered.
//
// Placed pieces (a second Table with Options::fixed, since 1.0.0): a prop neither moves nor is posed, so after its first
// drawing no program meets it. A stage on static_render_model meets every new one in the step it is drawn first (meet).
// The ones already standing are looked up by their entity id, a few in each world step (begin_look, next, inspect), only
// until they look as chosen: a row at rest costs nothing. The decisions are step's, as for creatures.
//
// Threads: set, retire, query and counts from tick threads; apply, visit and tend only from inside the client's render
// programs, which run one after another on its world's thread. "The tap's own" below is the stages' too. The
// lock is never held across a call into the game, and a model nobody changed takes none: the program keeps its own
// pointer to the plan and asks for the lock only when a newer plan is out. A row can change in the middle of a step, so
// the tap tells the table first (publish) and touches the game's registers only when the row still stands.
#pragma once
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cstdint>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <utility>
#include <vector>

#include "kiln_api.h"

namespace kcm {

using Clock = std::chrono::steady_clock;

struct Guid {
    uint64_t lo = 0, hi = 0;
    bool zero() const { return !lo && !hi; }
    friend bool operator==(const Guid& a, const Guid& b) { return a.lo == b.lo && a.hi == b.hi; }
    friend bool operator<(const Guid& a, const Guid& b) { return a.hi != b.hi ? a.hi < b.hi : a.lo < b.lo; }
    static Guid of(const uint8_t bytes[16]) {
        Guid g;
        std::memcpy(&g.lo, bytes, 8);
        std::memcpy(&g.hi, bytes + 8, 8);
        return g;
    }
    void put(uint8_t bytes[16]) const {
        std::memcpy(bytes, &lo, 8);
        std::memcpy(bytes + 8, &hi, 8);
    }
};

// The numbers of kiln_visuals.h (KILN_VISUALS_MODEL_*).
enum State : uint32_t { kOwn = 0, kLoading = 1, kChosen = 2, kRefused = 3 };
enum Reason : uint32_t {
    kNone = 0,
    kUnknownModel = 1,  // no such model in this game
    kSkeleton = 2,      // another skeleton
    kNotLoaded = 3,     // not there after kLoadLimit
    kLoadFailed = 4,    // the game's loader gave up
    kNotSwapped = 5,    // the game kept the old body
    kNoOwnModel = 6,    // this game can't name the creature's own model
};
constexpr uint32_t kReplace = 1u, kDrop = 2u;  // set flags (KILN_VISUALS_CREATURE_MODELS_*)

// What the client world knows under a row's id.
enum Match : uint32_t { kMatches, kAbsent, kOtherTemplate };
// Would a body of this model be drawn on the creature's skeleton.
enum Fit : uint32_t { kFits, kOtherSkeleton, kUnreadable };

// What met a row's creature and what stopped its change, counted since the row was last set (the 5-second line).
enum Count : uint32_t {
    kTapVisit,     // the drawing program (the tap)
    kStageVisit,   // a stage, for a creature drawn once
    kNotHere,      // not in the client world
    kTemplate,     // another template under the id
    kNoBody,       // no render instance yet
    kNoRenderer,   // no scene or model manager
    kNoInstance,   // the renderer doesn't know the body's handle
    kWaiting,      // the model is still loading
    kSwapped,      // a stage changed its body
    kNotMade,      // the game made no new body for a stage
    kNotRead,      // a stage could not read or write the old body or its handle
    kNotTaken,     // the game did not take the swap
    kBones,        // another skeleton, or a skin without joints: such a body is never drawn
    kBonesUnread,  // a model's skeleton can't be read
    kForeign,      // drawn with a model neither the creature's own nor one Kiln put there
    kCounts,
};
using Counts = std::array<uint32_t, kCounts>;

// Both in the program's own time (what it ran for), so a hitch or a loading screen counts for nothing.
constexpr auto kLoadLimit = std::chrono::seconds(10);
constexpr auto kSweepEvery = std::chrono::seconds(1);
constexpr auto kStepAtMost = std::chrono::milliseconds(100);
// A stage's own waiting, in world steps in a row: it leaves a creature alone that only waits for its model, and longer
// one whose swap failed (no free place for a body in that step, say), which it tries this often before the row is refused.
constexpr uint32_t kWaitSteps = 3, kRetrySteps = 60, kSwapTries = 5;
constexpr size_t kMaxCreatures = 4096, kMaxPieces = 8192;
constexpr uint32_t kLookAtMost = 64;  // placed pieces looked up in one world step

struct Options {
    size_t most = kMaxCreatures;
    // a creature the program left alone for this long holds no reference
    Clock::duration unseen = std::chrono::seconds(1);
    bool fixed = false;  // placed pieces
};
// All open pieces are looked at once in 128 steps at most, so a slow game still comes round before a reference goes.
constexpr Options kPieces{kMaxPieces, std::chrono::seconds(30), true};

struct Row {
    uint32_t entity;
    Guid templ;       // the row counts only while the entity has this template
    Guid model;       // zero: back to the own model
    Guid own;         // the template's model, as the caller resolved it (zero: unknown)
    uint32_t refusal; // a Reason known when the row is set: the creature keeps its own look
};

struct Seen {
    Guid templ;
    uint32_t state = kOwn, reason = kNone;
    uint32_t revision = 0;  // 0 until a body of this creature was seen; then +1 for every other model seen on it
    Guid own, drawn;        // drawn is zero while revision is 0
};

class Table {
    struct Choice {
        Guid templ, model, own;
        uint32_t refusal;
        uint64_t seq;
    };
    struct Track {
        // Under mu_: what query answers, and whether a body may wear another than its own model.
        Seen seen;
        bool dirty = false;
        std::atomic<bool> dropped{false};
        // The tap's own.
        uint64_t generation = 0;
        uint32_t refusal = 0;
        void* held = nullptr;
        void* held_models = nullptr;
        size_t holder = 0;  // in holders_ while held
        Guid held_model;
        Clock::duration waiting{}, last{};  // program time; waiting zero: not waiting
        bool jumped = false;
        uint32_t jumped_from = 0;  // the body that was to go
        bool tapped = false;       // the drawing program met it, and no stage has passed it since
        bool stage_seen = false;
        uint64_t stage_step = 0;  // the world step in which a stage last passed it
        uint32_t settled = 0;     // the body a stage found as it should be: it isn't looked at again while it stays
        uint32_t skip = 0;        // steps in which a stage leaves it alone
        uint32_t tries = 0;       // swaps that failed on the body it wears
        uint64_t rest = 0;        // a placed piece: the row's generation that needs no look any more
        bool listed = false;      // in open_
        std::array<std::atomic<uint32_t>, kCounts> counts{};
    };
    struct Entry {
        uint32_t entity = 0;
        Guid templ, model, own;  // model zero: a revert on its way
        uint32_t refusal = 0;
        uint64_t generation = 0;
        std::shared_ptr<Track> track;
    };
    struct Plan {
        std::vector<Entry> list;                              // by (own, entity)
        std::vector<std::pair<uint32_t, uint32_t>> entities;  // (entity, place in list), by entity
    };

    const Options options_;
    std::mutex mu_;
    std::map<uint32_t, std::map<KilnOwner, Choice>> choices_;
    std::map<uint32_t, Entry> entries_;  // one per entity: the newest choice, or a revert on its way
    std::shared_ptr<const Plan> plan_;
    std::atomic<uint64_t> version_{0};  // of plan_
    uint64_t sequence_ = 0, generation_ = 0;
    std::atomic<bool> planned_{false};
    std::atomic<uint32_t> reverting_{0};
    // The tap's own.
    std::shared_ptr<const Plan> mine_;
    uint64_t mine_version_ = 0;
    std::set<Guid> put_;  // every model Kiln has put on a body in this process
    std::vector<std::shared_ptr<Track>> holders_;
    size_t holder_at_ = 0, revert_at_ = 0;
    Clock::time_point next_tend_{};
    std::atomic<uint32_t> held_{0};
    Clock::time_point stepped_{};
    Clock::duration clock_{1}, swept_{};  // the program's own time
    std::vector<uint32_t> open_;  // placed pieces still to be looked at, by entity
    uint64_t open_version_ = 0;   // the plan open_ was made from
    uint64_t looked_ = ~uint64_t{0};
    size_t open_at_ = 0;
    uint32_t looks_left_ = 0;
    bool replan_ = false;  // rows went, and the plan without them isn't out yet (flush)

    static bool before(const Entry& a, const Entry& b) {
        return a.own == b.own ? a.entity < b.entity : a.own < b.own;
    }
    void publish_plan_locked() {
        auto next = std::make_shared<Plan>();
        next->list.reserve(entries_.size());
        uint32_t reverts = 0;
        for (const auto& [entity, e] : entries_) {
            next->list.push_back(e);
            reverts += e.model.zero();
        }
        std::sort(next->list.begin(), next->list.end(), before);
        next->entities.reserve(next->list.size());
        for (uint32_t i = 0; i < next->list.size(); ++i) next->entities.emplace_back(next->list[i].entity, i);
        std::sort(next->entities.begin(), next->entities.end());
        const bool empty = next->list.empty();
        planned_.store(!empty, std::memory_order_release);
        reverting_.store(reverts, std::memory_order_release);
        plan_ = empty ? nullptr : std::move(next);
        version_.fetch_add(1, std::memory_order_release);
    }
    // The tap's plan. Entries of the last one are gone after this call.
    const Plan* current_plan() {
        if (version_.load(std::memory_order_acquire) != mine_version_) {
            std::shared_ptr<const Plan> next;
            {
                std::lock_guard lock(mu_);
                next = plan_;
                mine_version_ = version_.load(std::memory_order_relaxed);
            }
            mine_.swap(next);  // the old one is freed here, outside the lock
        }
        return mine_.get();
    }
    static const Entry* find(const Plan& plan, uint32_t entity) {
        const auto i = std::lower_bound(plan.entities.begin(), plan.entities.end(), std::pair{entity, uint32_t{0}});
        return i == plan.entities.end() || i->first != entity ? nullptr : &plan.list[i->second];
    }
    static void count(Track& t, Count what) { t.counts[what].fetch_add(1, std::memory_order_relaxed); }
    // The program's own time: every call adds what passed since the last one, never more than kStepAtMost.
    void advance(Clock::time_point now) {
        if (now == Clock::time_point{}) now = Clock::now();
        if (stepped_ != Clock::time_point{}) clock_ += std::clamp<Clock::duration>(now - stepped_, {}, kStepAtMost);
        stepped_ = now;
    }
    static void restart(Track& t) {
        for (auto& c : t.counts) c.store(0, std::memory_order_relaxed);
    }
    void erase_locked(std::map<uint32_t, Entry>::iterator it) {
        it->second.track->dropped.store(true, std::memory_order_release);
        entries_.erase(it);
    }

    // The entry of one entity after its choices changed.
    void rebuild_locked(uint32_t entity, bool drop) {
        const auto c = choices_.find(entity);
        auto it = entries_.find(entity);
        const Choice* winner = nullptr;
        if (c != choices_.end()) {
            for (const auto& [owner, choice] : c->second)
                if (!winner || choice.seq > winner->seq) winner = &choice;
        }
        if (!winner) {
            if (c != choices_.end()) choices_.erase(c);
            if (it == entries_.end()) return;
            Entry& e = it->second;
            // Nothing to take off (no body wears anything of ours), or the bodies are gone: the row just goes.
            if (drop || !e.track->dirty || e.own.zero()) return erase_locked(it);
            if (e.model.zero()) return;
            e.model = {};
            e.refusal = 0;
            e.generation = ++generation_;
            e.track->seen.state = kLoading;
            e.track->seen.reason = kNone;
            restart(*e.track);
            return;
        }
        if (it != entries_.end() && !(it->second.templ == winner->templ)) {  // the id names another creature now
            erase_locked(it);
            it = entries_.end();
        }
        if (it == entries_.end()) {
            Entry e;
            e.entity = entity;
            e.track = std::make_shared<Track>();
            it = entries_.emplace(entity, std::move(e)).first;
        }
        Entry& e = it->second;
        if (e.generation && e.model == winner->model && e.own == winner->own && e.refusal == winner->refusal) return;
        e.templ = winner->templ;
        e.model = winner->model;
        e.own = winner->own;
        e.refusal = winner->refusal;
        e.generation = ++generation_;
        e.track->seen.state = e.refusal ? kRefused : kLoading;
        e.track->seen.reason = e.refusal;
        restart(*e.track);
    }

    template <class Game>
    void release(Track& t, Game& game, void* models) {
        if (!t.held) return;
        // The model manager lives as long as the game; with another one here the reference belongs to a freed renderer.
        if (models == t.held_models) game.release(models, t.held);
        t.held = nullptr;
        held_.fetch_sub(1, std::memory_order_acq_rel);
        // Remove immediately, even when this was the last reference and there's no later sweep.
        const size_t slot = t.holder;
        if (slot != holders_.size() - 1) {
            holders_[slot] = std::move(holders_.back());
            holders_[slot]->holder = slot;
        }
        holders_.pop_back();  // the sweep may have held the last reference to t
    }

    // False: the row changed meanwhile, and nothing may be done for the old one.
    bool publish(const Entry& e, uint32_t state, uint32_t reason, bool dirty) {
        std::lock_guard lock(mu_);
        const auto it = entries_.find(e.entity);
        if (it == entries_.end() || it->second.generation != e.generation) return false;
        e.track->seen.state = state;
        e.track->seen.reason = reason;
        e.track->dirty = dirty;
        return true;
    }
    void observe(Track& t, const Guid& model) {
        std::lock_guard lock(mu_);
        if (t.seen.revision && t.seen.drawn == model) return;
        t.seen.drawn = model;
        ++t.seen.revision;
    }
    // A revert that is done: the row goes.
    void finish(const Entry& e) {
        std::lock_guard lock(mu_);
        const auto it = entries_.find(e.entity);
        if (it == entries_.end() || it->second.generation != e.generation) return;
        erase_locked(it);
        e.track->rest = e.generation;
        // a base that goes back in one step: one new plan, not one for each piece
        if (options_.fixed) replan_ = true;
        else publish_plan_locked();
    }

    // Before the program's own creature: references whose row or creature is gone, and reverts whose creature is gone.
    template <class Event, class Game>
    void sweep(Event& event, Game& game) {
        if (held_.load(std::memory_order_acquire)) {
            void* models = game.models(event.frameBase);
            size_t left = options_.fixed ? std::min<size_t>(kLookAtMost, holders_.size()) : holders_.size();
            while (models && left-- && !holders_.empty()) {
                if (holder_at_ >= holders_.size()) holder_at_ = 0;
                Track& t = *holders_[holder_at_];
                if (t.held_models != models || t.dropped.load(std::memory_order_acquire) || clock_ - t.last > options_.unseen) {
                    t.waiting = {};
                    release(t, game, models);
                } else ++holder_at_;
            }
        }
        if (!reverting_.load(std::memory_order_acquire) || clock_ - swept_ < kSweepEvery) return;
        swept_ = clock_;
        const Plan* plan = current_plan();
        if (!plan) return;
        if (options_.fixed) {
            // inspect() checks active reverts. A refused one (e.g. the game chose its own stand-in)
            // can be at rest for good, so still retire it when the piece leaves.
            const auto n = std::min<size_t>(kLookAtMost, plan->list.size());
            for (size_t i = 0; i < n; ++i) {
                if (revert_at_ >= plan->list.size()) revert_at_ = 0;
                const Entry& e = plan->list[revert_at_++];
                if (e.model.zero() && e.track->rest == e.generation && game.gone(e.entity, e.templ)) finish(e);
            }
            return;
        }
        for (const Entry& e : plan->list)
            if (e.model.zero() && game.gone(e.entity, e.templ)) finish(e);
    }

    // `once`: a stage's creature. The game has no create for it to come, so without a body there is nothing to steer,
    // and Game::model_changed only notes the model for the stage to swap in.
    template <class Event, class Game>
    void step(Event& event, Game& game, const Entry& e, bool once) {
        Track& t = *e.track;
        if (t.generation != e.generation) {
            t.generation = e.generation;
            t.refusal = e.refusal;
            t.waiting = {};
            t.jumped = false;
            t.tries = 0;
        }
        t.last = clock_;
        const Guid target = t.refusal || e.model.zero() ? e.own : e.model;
        const auto settled = [&] { return t.refusal ? kRefused : target == e.own ? kOwn : kChosen; };
        const auto pending = [&] { return t.refusal ? kRefused : kLoading; };
        uint32_t handle = 0;
        if (!game.handle(event.stackPtr, &handle)) return count(t, kNoBody);
        void* models = game.models(event.frameBase);
        if (!models) return count(t, kNoRenderer);
        if (t.held && t.held_models != models) {
            release(t, game, models);
            t.waiting = {};
        }

        if (!handle) {  // the game makes the body now, with what the two registers hold
            count(t, kNoBody);
            if (!t.jumped || options_.fixed) release(t, game, models);  // hidden, or removed by the game
            t.jumped = false;
            t.waiting = {};
            const bool other = !(target == e.own);
            if (e.model.zero() && !other) return finish(e);
            const bool steer = other && !once;
            if (once && options_.fixed) t.skip = kWaitSteps;
            if (!publish(e, t.refusal ? kRefused : other ? kLoading : kOwn, t.refusal, steer)) return;
            if (steer) {
                put_.insert(target);
                event.modelLo = target.lo;
                event.modelHi = target.hi;
            }
            return;
        }

        void* model = nullptr;
        Guid drawn;
        if (!game.drawn(event.frameBase, handle, &model, &drawn)) return count(t, kNoInstance);
        bool failed = false;
        if (drawn == target) {
            t.jumped = false;
            if (game.ready(models, model, &failed)) {
                release(t, game, models);  // the body holds its own reference
                observe(t, drawn);
                t.waiting = {};
                if (e.model.zero() && !t.refusal) return finish(e);
                if (publish(e, settled(), t.refusal, !(target == e.own))) {
                    t.settled = handle;
                    t.rest = e.generation;
                }
                return;
            }
            if (t.waiting == Clock::duration{}) t.waiting = clock_;
            if (!(target == e.own) && (failed || clock_ - t.waiting > kLoadLimit))
                t.refusal = failed ? kLoadFailed : kNotLoaded;  // the next step takes it off again
            else t.skip = kWaitSteps;
            count(t, kWaiting);
            publish(e, pending(), t.refusal, !(drawn == e.own));
            return;
        }

        // The body wears something else. A stage changes only what is Kiln's to change: a model the game itself picked
        // for a creature it redraws (arachnophobia's stand-in) would be put back at once.
        if (once && !(drawn == e.own) && !put_.count(drawn)) {
            t.skip = kWaitSteps;
            count(t, kForeign);
            if (!options_.fixed || ++t.tries < kSwapTries) return;
            t.refusal = kNotSwapped;  // a piece nothing else will draw again: say so, and leave it
            t.rest = e.generation;
            release(t, game, models);
            publish(e, kRefused, t.refusal, true);
            return;
        }
        if (game.ready(models, model, &failed)) observe(t, drawn);
        const bool dirty = !(drawn == e.own);
        // Another body than the one that was to go: the creature was out of the client world meanwhile, and the game made
        // this one. (The drawing program comes back to the tap without a body in the same pass.)
        if (once && t.jumped_from != handle) {
            t.jumped = false;
            t.tries = 0;
        }
        if (t.jumped) {  // the branch didn't remove it: never jump again for this row
            count(t, kNotTaken);
            if (once) {
                t.skip = kRetrySteps;
                if (++t.tries < kSwapTries) {
                    t.jumped = false;
                    publish(e, pending(), t.refusal, dirty);
                    return;
                }
            }
            t.refusal = kNotSwapped;
            release(t, game, models);
            publish(e, kRefused, t.refusal, dirty);
            return;
        }
        if (game.can_wait()) {
            if (t.held && !(t.held_model == target)) release(t, game, models);
            if (!t.held) {
                void* wanted = game.acquire(models, target);
                if (!wanted) {
                    t.refusal = kUnknownModel;
                    publish(e, kRefused, t.refusal, dirty);
                    return;
                }
                t.held = wanted;
                t.held_models = models;
                t.held_model = target;
                t.waiting = clock_;
                held_.fetch_add(1, std::memory_order_acq_rel);
                t.holder = holders_.size();
                holders_.push_back(e.track);
            }
            failed = false;
            if (!game.ready(models, t.held, &failed)) {
                if (t.waiting == Clock::duration{}) t.waiting = clock_;
                if (!(target == e.own) && (failed || clock_ - t.waiting > kLoadLimit)) {
                    t.refusal = failed ? kLoadFailed : kNotLoaded;
                    release(t, game, models);
                }
                t.skip = kWaitSteps;
                count(t, kWaiting);
                publish(e, pending(), t.refusal, dirty);
                return;
            }
        }
        // Asked again here, where both models are loaded: when the row was set one may not have been readable, and a body
        // that doesn't fit would take the creature out of sight without a word.
        if ((once || options_.fixed) && !(target == e.own)) {
            const Fit fit = options_.fixed ? game.fits_piece(e.entity, e.own, target) : game.fits(e.own, target);
            if (fit != kFits) {
                count(t, fit == kOtherSkeleton ? kBones : kBonesUnread);
                t.refusal = kSkeleton;
                release(t, game, models);
                publish(e, kRefused, t.refusal, dirty);
                return;
            }
        }
        if (!publish(e, pending(), t.refusal, true)) return;
        put_.insert(target);
        event.nextIp = game.model_changed(target);
        t.jumped = true;
        t.jumped_from = handle;
    }

    // A piece with nothing to do until its row changes or the game draws it anew.
    static void rest(Track& t, const Entry& e) { t.rest = e.generation; }

public:
    explicit Table(const Options& options = {}) : options_(options) {}

    // The rows of one owner (tick thread). A zero model takes that entity's row away; kReplace makes the owner's rows
    // exactly these; kDrop: the bodies are gone (a world change), so nothing has to be taken off them. All or nothing.
    KilnResult set(KilnOwner owner, const Row* rows, uint32_t count, uint32_t flags) {
        if (!owner || (count && !rows) || (flags & ~(kReplace | kDrop))) return KILN_ERR_INVALID_ARGUMENT;
        for (uint32_t i = 0; i < count; ++i)
            if (!rows[i].entity || (!rows[i].model.zero() && rows[i].templ.zero())) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(mu_);
        std::vector<uint32_t> touched, listed;
        if (flags & kReplace) {
            listed.reserve(count);
            for (uint32_t i = 0; i < count; ++i) listed.push_back(rows[i].entity);
            std::sort(listed.begin(), listed.end());
        }
        const auto dropped = [&](uint32_t entity, const std::map<KilnOwner, Choice>& choice) {
            return (flags & kReplace) && choice.count(owner) && !std::binary_search(listed.begin(), listed.end(), entity);
        };
        size_t after = 0;  // changed creatures once this is applied
        for (const auto& [entity, choice] : choices_) after += choice.size() > 1 || !dropped(entity, choice);
        for (uint32_t i = 0; i < count; ++i) after += !rows[i].model.zero() && !choices_.count(rows[i].entity);
        if (after > options_.most) return KILN_ERR_BUFFER_TOO_SMALL;
        if (flags & kReplace) {
            for (auto& [entity, choice] : choices_)
                if (dropped(entity, choice)) {
                    choice.erase(owner);
                    touched.push_back(entity);
                }
            if (flags & kDrop) {  // reverts on their way go too
                for (const auto& [entity, e] : entries_)
                    if (e.model.zero()) touched.push_back(entity);
            }
        }
        for (uint32_t i = 0; i < count; ++i) {
            const Row& r = rows[i];
            if (r.model.zero()) {
                const auto c = choices_.find(r.entity);
                if (c != choices_.end()) c->second.erase(owner);
            } else {
                auto& mine = choices_[r.entity];
                const auto was = mine.find(owner);
                const bool same = was != mine.end() && was->second.model == r.model && was->second.templ == r.templ &&
                                  was->second.refusal == r.refusal;
                const uint64_t seq = same ? was->second.seq : ++sequence_;  // a repeat doesn't take over
                mine[owner] = Choice{r.templ, r.model, r.own, r.refusal, seq};
            }
            touched.push_back(r.entity);
        }
        for (const uint32_t entity : touched) rebuild_locked(entity, (flags & kDrop) != 0);
        if (!touched.empty()) publish_plan_locked();
        return KILN_OK;
    }

    // The owner is stopping: its rows go.
    void retire(KilnOwner owner) {
        if (owner) (void)set(owner, nullptr, 0, kReplace);
    }

    // Unload: every row goes and no reference is given back.
    void clear() {
        std::lock_guard lock(mu_);
        for (auto& [entity, e] : entries_) e.track->dropped.store(true, std::memory_order_release);
        choices_.clear();
        entries_.clear();
        publish_plan_locked();
    }

    bool query(uint32_t entity, Seen* out) {
        std::lock_guard lock(mu_);
        const auto it = entries_.find(entity);
        if (it == entries_.end()) return false;
        *out = it->second.track->seen;
        out->own = it->second.own;
        out->templ = it->second.templ;
        return true;
    }

    bool counts(uint32_t entity, Counts* out) {
        std::lock_guard lock(mu_);
        const auto it = entries_.find(entity);
        if (it == entries_.end()) return false;
        for (uint32_t i = 0; i < kCounts; ++i) (*out)[i] = it->second.track->counts[i].load(std::memory_order_relaxed);
        return true;
    }

    // Does the tap have anything to do: rows, or references to give back.
    bool wanted() const { return planned_.load(std::memory_order_acquire) || held_.load(std::memory_order_acquire); }

    // From a stage: has this creature a row, and is there anything that doesn't wait for one (tend).
    bool has(uint32_t entity) {
        const Plan* plan = current_plan();
        return plan && find(*plan, entity);
    }
    // What came of the swap visit asked for (from the stage, right after it).
    void note(uint32_t entity, Count what) {
        if (const Entry* e = mine_ ? find(*mine_, entity) : nullptr) count(*e->track, what);
    }
    bool tending() const { return held_.load(std::memory_order_acquire) || reverting_.load(std::memory_order_acquire); }

    // References whose row or creature is gone, and reverts whose creature is gone. Before any creature.
    template <class Event, class Game>
    void tend(Event& event, Game& game, Clock::time_point now = {}) {
        if (!tending()) return;
        advance(now);
        sweep(event, game);
    }

    // From inside the program, after attachment hiding had the registers with the creature's own model. The clock (tests
    // give their own) is read only when something waits or a changed creature is drawn.
    template <class Event, class Game>
    void apply(Event& event, Game& game, Clock::time_point now = {}) {
        if (tending()) {
            if (now == Clock::time_point{}) now = Clock::now();
            // The stages tend pieces once a step. Keep a fallback for scenes with only the dynamic
            // program, without walking pending references again for every entity in that program.
            if (!options_.fixed || now >= next_tend_) {
                if (options_.fixed) next_tend_ = now + std::chrono::milliseconds(16);
                tend(event, game, now);
            }
        }
        const Plan* plan = current_plan();
        if (!plan) return;
        const Guid own{event.modelLo, event.modelHi};
        const auto& list = plan->list;
        auto i = std::lower_bound(list.begin(), list.end(), own, [](const Entry& e, const Guid& g) { return e.own < g; });
        if (i == list.end() || !(i->own == own)) return;
        // The program's creature is asked for only when the model has a row.
        uint32_t entity = 0;
        if (!game.current(event.context, &entity)) return;
        i = std::lower_bound(i, list.end(), entity,
                             [&](const Entry& e, uint32_t id) { return e.own == own && e.entity < id; });
        if (i == list.end() || !(i->own == own) || i->entity != entity) return;
        Track& t = *i->track;
        t.tapped = true;  // the stages leave this one alone
        count(t, kTapVisit);
        if (const Match m = game.match(entity, i->templ); m != kMatches)
            return count(t, m == kAbsent ? kNotHere : kTemplate);
        advance(now);
        // Placed pieces always swap create-first, including when highlighted. If the drawing program stops
        // meeting this one while it waits, leave it on the stage's list.
        if (options_.fixed) {
            if (t.generation == i->generation && t.skip) {
                --t.skip;
                t.last = clock_;
                return;
            }
            t.skip = 0;
            t.rest = 0;
            if (!std::exchange(t.listed, true)) open_.push_back(entity);
        }
        step(event, game, *i, options_.fixed);
        flush();
    }

    // One creature of a stage's slice, for the creatures drawn once, which the tap never meets. `step_no` is the world's
    // step: the first stage to pass a creature in a step handles it, and never one the drawing program met. One that
    // looks as it should, or only waits, costs a look at its body's handle at most; a step in which no stage met it (it was
    // out of the client world) ends that.
    template <class Event, class Game>
    void visit(Event& event, Game& game, uint32_t entity, uint64_t step_no, Clock::time_point now = {}) {
        const Plan* plan = current_plan();
        const Entry* e = plan ? find(*plan, entity) : nullptr;
        if (!e) return;
        Track& t = *e->track;
        if (t.stage_seen && t.stage_step == step_no) return;
        const bool first = !t.stage_seen;
        if (t.stage_step + 1 != step_no || t.generation != e->generation) t.settled = t.skip = 0;
        t.stage_seen = true;
        t.stage_step = step_no;
        if (std::exchange(t.tapped, false)) return;  // the drawing program's creature
        count(t, kStageVisit);
        // the first pass leaves one step in which the tap can claim it; without an own model there is nothing to name
        if (first || e->own.zero()) return;
        if (t.skip) {
            --t.skip;
            t.last = clock_;
            return;
        }
        if (uint32_t body = 0; t.settled && game.handle(event.stackPtr, &body) && body == t.settled) return;
        t.settled = 0;
        if (const Match m = game.match(entity, e->templ); m != kMatches)
            return count(t, m == kAbsent ? kNotHere : kTemplate);
        advance(now);
        step(event, game, *e, true);
    }

    // ---- placed pieces (Options::fixed), from the client world's thread as visit is ----

    // The plan without the rows that are done. After the last piece of a call.
    void flush() {
        if (!std::exchange(replan_, false)) return;
        std::lock_guard lock(mu_);
        publish_plan_locked();
    }

    // From the stage on static_render_model: the game has just drawn this new entity for the first time. `later`: there is
    // no time left for it in this step.
    template <class Event, class Game>
    void meet(Event& event, Game& game, uint32_t entity, bool later, Clock::time_point now = {}) {
        const Plan* plan = current_plan();
        const Entry* e = plan ? find(*plan, entity) : nullptr;
        if (!e || e->own.zero()) return;
        Track& t = *e->track;
        t.rest = 0;
        t.settled = t.skip = t.tries = 0;
        t.tapped = t.jumped = false;
        if (!std::exchange(t.listed, true)) open_.push_back(entity);  // until it was seen to look as chosen
        count(t, kStageVisit);
        if (later || game.match(entity, e->templ) != kMatches) return;  // the look has it, and says why
        advance(now);
        step(event, game, *e, true);
    }

    // True once for every world step.
    bool new_step(uint64_t step_no) { return std::exchange(looked_, step_no) != step_no; }
    // Is there a piece to look at. Then next() until it says no, inspect() for each, and flush().
    bool begin_look() {
        const Plan* plan = current_plan();
        if (open_version_ != mine_version_) {
            open_version_ = mine_version_;
            for (const uint32_t entity : open_)
                if (const Entry* e = plan ? find(*plan, entity) : nullptr) e->track->listed = false;
            open_.clear();
            if (plan)
                for (const Entry& e : plan->list)
                    if ((e.track->listed = e.track->rest != e.generation)) open_.push_back(e.entity);
        }
        looks_left_ = static_cast<uint32_t>(std::min<size_t>(kLookAtMost, open_.size()));
        return looks_left_ != 0;
    }
    bool next(uint32_t* entity) {
        while (looks_left_ && !open_.empty()) {
            --looks_left_;
            if (open_at_ >= open_.size()) open_at_ = 0;
            const Entry* e = mine_ ? find(*mine_, open_[open_at_]) : nullptr;
            if (e && e->track->rest != e->generation) {
                *entity = open_[open_at_++];
                return true;
            }
            if (e) e->track->listed = false;
            open_[open_at_] = open_.back();
            open_.pop_back();
        }
        return false;
    }
    // `component` gives the entity's ModelComponent, or null. An entity that isn't in the client world needs no look:
    // when it comes, the game draws it and meet has it.
    template <class Event, class Game, class Component>
    void inspect(Event& event, Game& game, uint32_t entity, Component&& component, Clock::time_point now = {}) {
        const Entry* e = mine_ ? find(*mine_, entity) : nullptr;
        if (!e) return;
        Track& t = *e->track;
        if (e->own.zero()) return rest(t, *e);  // refused when it was set
        if (std::exchange(t.tapped, false)) return;  // the drawing program draws it at the moment
        if (t.generation != e->generation) t.skip = 0;
        advance(now);
        if (t.skip) {
            --t.skip;
            t.last = clock_;
            return;
        }
        count(t, kStageVisit);
        if (const Match m = game.match(entity, e->templ); m != kMatches) {
            count(t, m == kAbsent ? kNotHere : kTemplate);
            if (!game.gone(entity, e->templ)) {  // the world can't say now
                t.skip = kWaitSteps;
                return;
            }
            if (t.held) release(t, game, game.models(event.frameBase));
            t.waiting = {};
            if (e->model.zero()) return finish(*e);
            const uint32_t refusal = t.generation == e->generation ? t.refusal : e->refusal;
            publish(*e, refusal ? kRefused : kLoading, refusal, false);
            return rest(t, *e);
        }
        event.stackPtr = component(entity);
        if (!event.stackPtr) {
            t.skip = kRetrySteps;
            return count(t, kNoBody);
        }
        step(event, game, *e, true);
    }
    size_t open() const { return open_.size(); }  // tests
};
}  // namespace kcm
