// SPDX-License-Identifier: MIT
// Which model each changed creature is drawn with, and the change itself (kiln.visuals, creature_model.cpp): no game
// access here, tests/creature_model_test.cpp runs it.
//
// The game's dynamic_render_model program has the creature's own model in two registers, and makes a render instance with
// it when the creature has none. For a creature with a row the tap puts the chosen model there. A creature that already
// has an instance with another model is sent through the game's own "model changed" branch, which removes the instance and
// comes back to the tap: old and new change places in one pass. That happens only once the new model is loaded (Kiln takes
// a reference on it, which starts the load, and gives it back when the new body holds its own). What is drawn is read from
// the instance, not remembered.
//
// Threads: set, retire and query from tick threads; apply only from inside the program (the client's world thread). The
// lock is never held across a call into the game, and a model nobody changed takes none: the program keeps its own
// pointer to the plan and asks for the lock only when a newer plan is out. A row can change in the middle of a step, so
// the tap tells the table first (publish) and touches the game's registers only when the row still stands.
#pragma once
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdint>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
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

// Both in the program's own time (what it ran for), so a hitch or a loading screen counts for nothing.
constexpr auto kLoadLimit = std::chrono::seconds(10);
constexpr auto kUnseen = std::chrono::seconds(1);  // a creature the program left alone for this long holds no reference
constexpr auto kStepAtMost = std::chrono::milliseconds(100);
constexpr size_t kMaxCreatures = 4096;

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
        Guid held_model;
        Clock::duration waiting{}, last{};  // program time; waiting zero: not waiting
        bool jumped = false;
    };
    struct Entry {
        uint32_t entity = 0;
        Guid templ, model, own;  // model zero: a revert on its way
        uint32_t refusal = 0;
        uint64_t generation = 0;
        std::shared_ptr<Track> track;
    };
    using Plan = std::vector<Entry>;  // by (own, entity)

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
    std::vector<std::shared_ptr<Track>> holders_;
    std::atomic<uint32_t> held_{0};
    Clock::time_point stepped_{};
    Clock::duration clock_{1}, swept_{};  // the program's own time

    static bool before(const Entry& a, const Entry& b) {
        return a.own == b.own ? a.entity < b.entity : a.own < b.own;
    }
    void publish_plan_locked() {
        auto next = std::make_shared<Plan>();
        next->reserve(entries_.size());
        uint32_t reverts = 0;
        for (const auto& [entity, e] : entries_) {
            next->push_back(e);
            reverts += e.model.zero();
        }
        std::sort(next->begin(), next->end(), before);
        planned_.store(!next->empty(), std::memory_order_release);
        reverting_.store(reverts, std::memory_order_release);
        plan_ = next->empty() ? nullptr : std::move(next);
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
    }

    template <class Game>
    void release(Track& t, Game& game, void* models) {
        if (!t.held) return;
        // The model manager lives as long as the game; with another one here the reference belongs to a freed renderer.
        if (models == t.held_models) game.release(models, t.held);
        t.held = nullptr;
        held_.fetch_sub(1, std::memory_order_acq_rel);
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
        publish_plan_locked();
    }

    // Before the program's own creature: references whose row or creature is gone, and reverts whose creature is gone.
    template <class Event, class Game>
    void sweep(Event& event, Game& game) {
        if (held_.load(std::memory_order_acquire)) {
            void* models = game.models(event.frameBase);
            for (size_t i = 0; models && i < holders_.size();) {
                Track& t = *holders_[i];
                if (t.held && (t.dropped.load(std::memory_order_acquire) || clock_ - t.last > kUnseen)) {
                    release(t, game, models);
                    t.waiting = {};
                }
                if (!t.held) holders_.erase(holders_.begin() + static_cast<ptrdiff_t>(i));
                else ++i;
            }
        }
        if (!reverting_.load(std::memory_order_acquire) || clock_ - swept_ < kUnseen) return;
        swept_ = clock_;
        const Plan* plan = current_plan();
        if (!plan) return;
        for (const Entry& e : *plan)
            if (e.model.zero() && game.gone(e.entity, e.templ)) finish(e);
    }

    template <class Event, class Game>
    void step(Event& event, Game& game, const Entry& e) {
        Track& t = *e.track;
        if (t.generation != e.generation) {
            t.generation = e.generation;
            t.refusal = e.refusal;
            t.waiting = {};
            t.jumped = false;
        }
        t.last = clock_;
        const Guid target = t.refusal || e.model.zero() ? e.own : e.model;
        const auto settled = [&] { return t.refusal ? kRefused : target == e.own ? kOwn : kChosen; };
        const auto pending = [&] { return t.refusal ? kRefused : kLoading; };
        uint32_t handle = 0;
        if (!game.handle(event.stackPtr, &handle)) return;
        void* models = game.models(event.frameBase);
        if (!models) return;

        if (!handle) {  // the game makes the body now, with what the two registers hold
            if (!t.jumped) release(t, game, models);  // hidden, or removed by the game: nothing to wait for
            t.jumped = false;
            t.waiting = {};
            const bool other = !(target == e.own);
            if (e.model.zero() && !other) return finish(e);
            if (!publish(e, t.refusal ? kRefused : other ? kLoading : kOwn, t.refusal, other)) return;
            if (other) {
                event.modelLo = target.lo;
                event.modelHi = target.hi;
            }
            return;
        }

        void* model = nullptr;
        Guid drawn;
        if (!game.drawn(event.frameBase, handle, &model, &drawn)) return;
        bool failed = false;
        if (drawn == target) {
            t.jumped = false;
            if (game.ready(models, model, &failed)) {
                release(t, game, models);  // the body holds its own reference
                observe(t, drawn);
                t.waiting = {};
                if (e.model.zero() && !t.refusal) return finish(e);
                publish(e, settled(), t.refusal, !(target == e.own));
                return;
            }
            if (t.waiting == Clock::duration{}) t.waiting = clock_;
            if (!(target == e.own) && (failed || clock_ - t.waiting > kLoadLimit))
                t.refusal = failed ? kLoadFailed : kNotLoaded;  // the next step takes it off again
            publish(e, pending(), t.refusal, !(drawn == e.own));
            return;
        }

        // The body wears something else.
        if (game.ready(models, model, &failed)) observe(t, drawn);
        const bool dirty = !(drawn == e.own);
        if (t.jumped) {  // the branch didn't remove it: never jump again for this row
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
                const auto same = [&](const std::shared_ptr<Track>& h) { return h.get() == &t; };
                if (std::none_of(holders_.begin(), holders_.end(), same)) holders_.push_back(e.track);
            }
            failed = false;
            if (!game.ready(models, t.held, &failed)) {
                if (t.waiting == Clock::duration{}) t.waiting = clock_;
                if (!(target == e.own) && (failed || clock_ - t.waiting > kLoadLimit)) {
                    t.refusal = failed ? kLoadFailed : kNotLoaded;
                    release(t, game, models);
                }
                publish(e, pending(), t.refusal, dirty);
                return;
            }
        }
        if (!publish(e, pending(), t.refusal, true)) return;
        event.nextIp = game.model_changed();
        t.jumped = true;
    }

public:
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
        if (after > kMaxCreatures) return KILN_ERR_BUFFER_TOO_SMALL;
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

    // Does the tap have anything to do: rows, or references to give back.
    bool wanted() const { return planned_.load(std::memory_order_acquire) || held_.load(std::memory_order_acquire); }

    // From inside the program, after attachment hiding had the registers with the creature's own model. The clock (tests
    // give their own) is read only when something waits or a changed creature is drawn.
    template <class Event, class Game>
    void apply(Event& event, Game& game, Clock::time_point now = {}) {
        bool timed = false;
        const auto advance = [&] {
            if (timed) return;
            timed = true;
            if (now == Clock::time_point{}) now = Clock::now();
            if (stepped_ != Clock::time_point{}) clock_ += std::clamp<Clock::duration>(now - stepped_, {}, kStepAtMost);
            stepped_ = now;
        };
        if (held_.load(std::memory_order_acquire) || reverting_.load(std::memory_order_acquire)) {
            advance();
            sweep(event, game);
        }
        const Plan* plan = current_plan();
        if (!plan) return;
        const Guid own{event.modelLo, event.modelHi};
        auto i = std::lower_bound(plan->begin(), plan->end(), own, [](const Entry& e, const Guid& g) { return e.own < g; });
        if (i == plan->end() || !(i->own == own)) return;
        // The program's creature is asked for only when the model has a row.
        uint32_t entity = 0;
        if (!game.current(event.context, &entity)) return;
        i = std::lower_bound(i, plan->end(), entity,
                             [&](const Entry& e, uint32_t id) { return e.own == own && e.entity < id; });
        if (i == plan->end() || !(i->own == own) || i->entity != entity) return;
        if (!game.template_matches(entity, i->templ)) return;
        advance();
        step(event, game, *i);
    }
};
}  // namespace kcm
