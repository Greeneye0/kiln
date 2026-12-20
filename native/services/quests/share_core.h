// SPDX-License-Identifier: MIT
// kiln.knowledge's shared progression (0.2.0-dev.32.13, lane knowledge-share) without Windows or game memory, so
// tests/share_test.cpp runs it on the host:
//  - queue_limit / step_budget: the grants a step may make next to the game's own knowledge operations.
//  - plan: what one id needs to reach a value (nothing, one grant, a grant per missing flag, or nothing it can do).
//  - CatchUp / wake / run: one catch-up's state; run() advances it through a step with the reads and the game's apply
//    passed in (knowledge.cpp passes the real ones, inside the game's knowledge update).
//  - Book: the catch-ups (live and the last final ones), their ids, start checks, cancel, player left, world stop.
// No locking here: knowledge.cpp guards a Book with its own mutex.
#pragma once
#include <algorithm>
#include <bit>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <deque>
#include <memory>
#include <vector>

#include "kiln_knowledge.h"

namespace kiln::knowledge::share {

constexpr uint32_t kMaxEntries = 65536;    // ids one catch-up may hold
constexpr uint32_t kMaxLive = 64;          // catch-ups not final at once
constexpr uint32_t kKeepFinal = 64;        // final ones kept for catchup_status
constexpr uint32_t kDefaultPerStep = 256;  // grants a catch-up makes a step when the request says 0
constexpr uint32_t kChecksPerStep = 4096;  // ids looked at a step, all catch-ups together: a step's reads stay bounded
constexpr uint64_t kRecordWait = 600;      // steps a catch-up waits for the player's character record

// The game's knowledge queue holds `capacity` operations a step; Kiln stays 1/64 below it (2048 -> 2016, the limit
// shared-progression mods keep to). Kiln's margin, the capacity is sigdb's quests/queue.capacity.
inline uint32_t queue_limit(uint32_t capacity) { return capacity - capacity / 64; }

// Grants left for this step: the limit less the game's own operations this step and Kiln's single requests.
inline uint32_t step_budget(uint32_t limit, uint32_t game_ops, uint32_t requests) {
    const uint64_t used = static_cast<uint64_t>(game_ops) + requests;
    return used >= limit ? 0u : static_cast<uint32_t>(limit - used);
}

// ---------------------------------------------------------------------------------------------- one id --------
enum class Need : uint8_t { Reached, Grant, Skip };
struct Plan {
    Need need = Need::Reached;
    uint32_t count = 0;       // grants
    uint32_t value[32] = {};  // each grant's value for KILN_KNOW_OP_GRANT: Bool 1, Counter the amount, Flags the flag index
};

// What raises `current` to at least `target` for a player object of `type` (KILN_KNOW_NONE: the id has none) whose
// Flags are `expected`. Values above the target stay; a target of 0 asks for nothing.
inline Plan plan(uint8_t type, uint32_t expected, uint32_t current, uint32_t target) {
    Plan p;
    if (type != KILN_KNOW_BOOL && type != KILN_KNOW_COUNTER && type != KILN_KNOW_FLAGS) {
        p.need = Need::Skip;
        return p;
    }
    if (target == 0) return p;
    switch (type) {
    case KILN_KNOW_BOOL:
        if (current == 0) p.need = Need::Grant, p.count = 1, p.value[0] = 1;
        break;
    case KILN_KNOW_COUNTER:
        if (current < target) p.need = Need::Grant, p.count = 1, p.value[0] = target - current;
        break;
    default: {
        const uint32_t wanted = target & expected;
        if (!wanted) {
            p.need = Need::Skip;
            break;
        }
        for (uint32_t miss = wanted & ~current; miss; miss &= miss - 1)
            p.value[p.count++] = static_cast<uint32_t>(std::countr_zero(miss));
        if (p.count) p.need = Need::Grant;
        break;
    }
    }
    return p;
}

// ---------------------------------------------------------------------------------------------- one catch-up --
struct Look {
    bool ok = false;                // false: the player's map did not read
    uint8_t type = KILN_KNOW_NONE;  // the player object's type (KILN_KNOW_NONE: no player object of that id)
    uint32_t expected = 0;          // its flags (Flags)
    uint32_t current = 0;           // the player's value now
};
enum class Outcome : uint8_t {
    Applied,  // the game applied it
    Already,  // nothing to do any more (the player has it now): no game call
    Failed,   // the game was called and the value did not rise
    Fault,    // the game's apply faulted: the catch-up fails
    Gone,     // the player's map is gone (the player left)
};
struct Grant {
    Outcome outcome = Outcome::Applied;
    uint32_t dropped = 0;  // XP entries taken out
    char why[96] = {};
};

struct CatchUp {
    uint64_t id = 0;
    KilnOwner owner = 0;
    KilnEntity target = 0;
    uint64_t session = 0;  // the character it raises (knowledge.cpp session_of; 0: not known)
    uint32_t flags = 0, per_step = kDefaultPerStep, queue_below = 0;
    std::vector<KilnKnowledgeEntry> entries;
    uint32_t cursor = 0;  // the next entry
    Plan cur{};           // the entry being raised (cur_active)
    uint8_t cur_type = KILN_KNOW_NONE;
    uint32_t cur_next = 0;
    uint32_t cur_value = 0, cur_failed = 0;  // what the player has once it is reached; st.failed before its grants
    bool cur_active = false;
    uint32_t record_gen = 0;  // the player's records seen when it started running
    KilnKnowledgeCatchUpStatus st{};
    bool final() const { return st.state >= KILN_KNOW_CATCHUP_DONE; }
};

inline void say(KilnKnowledgeCatchUpStatus& st, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(st.reason, sizeof st.reason, fmt, ap);
    va_end(ap);
}
inline void finish(CatchUp& c, uint32_t state, uint64_t step) {
    c.st.state = state;
    c.st.finished_step = step;
    c.cur_active = false;
}

// A WAITING catch-up starts once the world's knowledge update runs and the player's character record arrived (it
// replaces the player's map: grants before it would be lost), or with KILN_KNOW_CATCHUP_NOW, or after kRecordWait
// steps. `record_seen`: the record arrived since the player's block was activated; `record_gen`: records seen so far.
inline void wake(CatchUp& c, bool applying, bool record_seen, uint32_t record_gen, uint64_t step) {
    if (c.st.state != KILN_KNOW_CATCHUP_WAITING) return;
    if (!applying) {
        say(c.st, "waiting for the world's knowledge update (the world is loading)");
        return;
    }
    const bool late = step >= c.st.submitted_step + kRecordWait;
    if (!(c.flags & KILN_KNOW_CATCHUP_NOW) && !record_seen && !late) {
        say(c.st, "waiting for player %u's character record", c.target);
        return;
    }
    c.st.state = KILN_KNOW_CATCHUP_RUNNING;
    c.record_gen = record_gen;
    if (!(c.flags & KILN_KNOW_CATCHUP_NOW) && !record_seen)
        say(c.st, "started without player %u's character record (not seen within %llu steps)", c.target,
            static_cast<unsigned long long>(kRecordWait));
    else
        c.st.reason[0] = 0;
}

// The player's character record arrived (again) while it runs: the record replaced the map, so every id is looked
// at again (applied grants stay counted).
inline void record_again(CatchUp& c, uint32_t record_gen) {
    if (c.st.state != KILN_KNOW_CATCHUP_RUNNING || record_gen == c.record_gen) return;
    c.record_gen = record_gen;
    c.cursor = 0;
    c.cur_active = false;
    c.st.reached = c.st.raised = c.st.skipped = 0;
    say(c.st, "player %u's character record arrived: every id is checked again", c.target);
}

// One step of a RUNNING catch-up. grants / checks: what is left of this step's budgets (decreased). look(id) -> Look;
// apply(id, type, value, bool no_experience) -> Grant; reached(id, value): the player has at least that of the entry (a Bool: 1,
// a Flags entry: those flags), granted or there before. Returns true when it applied at least one grant.
template <class LookFn, class ApplyFn, class ReachedFn>
bool run(CatchUp& c, uint32_t& grants, uint32_t& checks, uint64_t step, LookFn&& look, ApplyFn&& apply, ReachedFn&& reached) {
    if (c.st.state != KILN_KNOW_CATCHUP_RUNNING) return false;
    uint32_t mine = std::min(grants, c.per_step);
    const uint32_t applied_before = c.st.applied;
    const bool no_xp = (c.flags & KILN_KNOW_CATCHUP_NO_EXPERIENCE) != 0;
    bool spent = false;
    while (c.cursor < c.entries.size() && !spent) {
        const KilnKnowledgeEntry e = c.entries[c.cursor];
        if (!c.cur_active) {
            if (!checks) break;
            --checks;
            const Look l = look(e.id);
            if (!l.ok) {
                say(c.st, "player %u's knowledge map did not read", c.target);
                finish(c, KILN_KNOW_CATCHUP_FAILED, step);
                break;
            }
            c.cur = plan(l.type, l.expected, l.current, e.value);
            c.cur_value = l.type == KILN_KNOW_BOOL ? 1u : l.type == KILN_KNOW_FLAGS ? e.value & l.expected : e.value;
            if (c.cur.need != Need::Grant) {
                ++c.st.reached;
                if (c.cur.need == Need::Skip) ++c.st.skipped;
                else reached(e.id, c.cur_value);
                ++c.cursor;
                continue;
            }
            // Do not cache a Counter's delta without a grant budget: the player's value can rise before next step.
            // Keep cur_active false so the next turn reads and plans it again.
            if (!mine) break;
            ++c.st.raised;
            c.cur_type = l.type;
            c.cur_next = 0;
            c.cur_failed = c.st.failed;
            c.cur_active = true;
        }
        while (c.cur_next < c.cur.count) {
            if (!mine) {
                spent = true;
                break;
            }
            const Grant g = apply(e.id, c.cur_type, c.cur.value[c.cur_next], no_xp);
            if (g.outcome == Outcome::Fault || g.outcome == Outcome::Gone) {
                if (g.outcome == Outcome::Fault) ++c.st.failed;
                say(c.st, "%s", g.why[0] ? g.why : "the game's knowledge apply faulted");
                finish(c, g.outcome == Outcome::Gone ? KILN_KNOW_CATCHUP_PLAYER_LEFT : KILN_KNOW_CATCHUP_FAILED, step);
                break;
            }
            ++c.cur_next;
            if (g.outcome == Outcome::Already) continue;
            --mine;
            --grants;
            if (g.outcome == Outcome::Applied) {
                ++c.st.applied;
                c.st.experience_dropped += g.dropped;
            } else {
                ++c.st.failed;
                say(c.st, "%s", g.why[0] ? g.why : "a grant did not raise the value");
            }
        }
        if (c.final()) break;
        if (c.cur_next >= c.cur.count) {
            c.cur_active = false;
            ++c.st.reached;
            ++c.cursor;
            if (c.st.failed == c.cur_failed) reached(e.id, c.cur_value);
        }
    }
    if (!c.final() && c.cursor >= c.entries.size()) {
        if (c.st.failed == 0) c.st.reason[0] = 0;
        finish(c, KILN_KNOW_CATCHUP_DONE, step);
    }
    const bool any = c.st.applied != applied_before;
    if (any) ++c.st.steps;
    return any;
}
template <class LookFn, class ApplyFn>
bool run(CatchUp& c, uint32_t& grants, uint32_t& checks, uint64_t step, LookFn&& look, ApplyFn&& apply) {
    return run(c, grants, checks, step, look, apply, [](uint32_t, uint32_t) {});
}

// ---------------------------------------------------------------------------------------------- the book ------
class Book {
public:
    // The request's own shape (the caller checks features, the world and the player). INVALID_ARGUMENT or OK.
    static KilnResult check(const KilnKnowledgeCatchUpRequest* r) {
        if (!r || r->size < sizeof(KilnKnowledgeCatchUpRequest) || r->target == 0 || r->target > 1023 || !r->entries ||
            r->count == 0 || r->count > kMaxEntries ||
            (r->flags & ~static_cast<uint32_t>(KILN_KNOW_CATCHUP_NO_EXPERIENCE | KILN_KNOW_CATCHUP_NOW)) != 0)
            return KILN_ERR_INVALID_ARGUMENT;
        return KILN_OK;
    }

    // A new catch-up (WAITING): BUFFER_TOO_SMALL with kMaxLive live ones.
    KilnResult add(KilnOwner owner, const KilnKnowledgeCatchUpRequest* r, uint64_t step, uint64_t* out_id, uint64_t session = 0) {
        if (const KilnResult rc = check(r); rc != KILN_OK) return rc;
        if (live_.size() >= kMaxLive) return KILN_ERR_BUFFER_TOO_SMALL;
        auto c = std::make_unique<CatchUp>();
        c->id = next_++;
        c->owner = owner;
        c->target = r->target;
        c->session = session;
        c->flags = r->flags;
        c->per_step = r->per_step ? r->per_step : kDefaultPerStep;
        c->queue_below = r->queue_below;
        c->entries.assign(r->entries, r->entries + r->count);
        c->st.size = sizeof c->st;
        c->st.state = KILN_KNOW_CATCHUP_WAITING;
        c->st.id = c->id;
        c->st.target = r->target;
        c->st.entries = r->count;
        c->st.submitted_step = step;
        say(c->st, "waiting for the next knowledge update");
        if (out_id) *out_id = c->id;
        live_.push_back(std::move(c));
        return KILN_OK;
    }

    KilnResult status(uint64_t id, KilnKnowledgeCatchUpStatus* out) const {
        if (!out) return KILN_ERR_INVALID_ARGUMENT;
        const KilnKnowledgeCatchUpStatus* s = nullptr;
        for (const auto& c : live_)
            if (c->id == id) s = &c->st;
        for (const auto& d : done_)
            if (d.id == id) s = &d;
        if (!s) return KILN_ERR_NOT_FOUND;
        const uint32_t size = out->size ? std::min<uint32_t>(out->size, sizeof *s) : sizeof *s;
        std::memcpy(out, s, size);
        out->size = size;
        return KILN_OK;
    }

    // Ends a live one now (CANCELLED); NOT_FOUND when it is final or unknown.
    KilnResult cancel(uint64_t id, uint64_t step) {
        for (auto& c : live_)
            if (c->id == id && !c->final()) {
                say(c->st, "cancelled");
                finish(*c, KILN_KNOW_CATCHUP_CANCELLED, step);
                return KILN_OK;
            }
        return KILN_ERR_NOT_FOUND;
    }

    // The retiring observer cannot allocate a live() snapshot. Leave final records for Post.
    void cancel_owner(KilnOwner owner, uint64_t step) {
        for (auto& c : live_)
            if (c->owner == owner && !c->final()) {
                say(c->st, "the calling mod unloaded");
                finish(*c, KILN_KNOW_CATCHUP_CANCELLED, step);
            }
    }

    // The target's live ones end: the player left.
    void left(KilnEntity target, uint64_t step) {
        for (auto& c : live_)
            if (c->target == target && !c->final()) {
                say(c->st, "player %u left", target);
                finish(*c, KILN_KNOW_CATCHUP_PLAYER_LEFT, step);
            }
    }

    // Every live one fails (the world stopped, or the apply was turned off).
    void stop_all(uint64_t step, const char* why) {
        for (auto& c : live_)
            if (!c->final()) {
                say(c->st, "%s", why);
                finish(*c, KILN_KNOW_CATCHUP_FAILED, step);
            }
    }

    // Final ones leave the live list (their status stays for the last kKeepFinal; `out` gets a copy of each). Returns
    // how many retired.
    uint32_t retire(std::vector<KilnKnowledgeCatchUpStatus>* out = nullptr) {
        uint32_t n = 0;
        for (auto it = live_.begin(); it != live_.end();) {
            if ((*it)->final()) {
                if (out) out->push_back((*it)->st);
                done_.push_back((*it)->st);
                if (done_.size() > kKeepFinal) done_.pop_front();
                it = live_.erase(it);
                ++n;
            } else {
                ++it;
            }
        }
        return n;
    }

    // The live ones in start order; `first` rotates who goes first from step to step (a fair share of the budget).
    std::vector<CatchUp*> live(uint64_t rotate = 0) {
        std::vector<CatchUp*> out;
        const size_t n = live_.size();
        for (size_t i = 0; i < n; ++i) out.push_back(live_[(i + rotate) % n].get());
        return out;
    }
    uint32_t live_count() const {
        uint32_t n = 0;
        for (const auto& c : live_) n += !c->final();
        return n;
    }

private:
    std::vector<std::unique_ptr<CatchUp>> live_;
    std::deque<KilnKnowledgeCatchUpStatus> done_;
    uint64_t next_ = 1;
};

}  // namespace kiln::knowledge::share
