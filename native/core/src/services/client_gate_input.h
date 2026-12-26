// SPDX-License-Identifier: MIT
// localPlayer.input on the Gate (v1-gate-local): a mod's request plays one step through kiln.client.game_input's own plays
// (kiln_client_game_input.h "Plays", the path Kiln.Client's GameInputPlayer takes), under the mod's owner, and its result
// comes when the game decided the step. Header only, so the host tests run it on the real Gate core and the real service:
//  - step_from_args: the schema's checked arguments (schema/registry/localPlayer.json input) to the service's step; what the
//    schema cannot say (a press needs an action, a select or selectAmmo a slot, the stick both halves) is refused gate:range;
//  - Plays: the binder. One play per (owner, whileUnfocused), made at the owner's first request and ended when it has no
//    unfinished step left. A request answers PENDING once its step is queued and the step's done answers the Gate (once:
//    Table::complete); a step refused at once is answered at once. A release goes to the play that holds the action for
//    that owner, whatever its whileUnfocused, so it always finds its hold: each hold keeps one of the play's 16 unfinished
//    steps for its release (other steps are refused gate:queue_full first), and a release never makes a play (the service's
//    64 subscriptions cannot refuse it). A revoked owner's plays end without a done (the service's rule): owner_gone answers
//    their open requests gate:revoked first.
// Threads: requests come at the client's Gate turn and dones at the input writer's samples, both on the game's main thread;
// owner_gone may come from another. An ended play's dones come on the thread that ended it: this binder alone, which gives no
// play's handle away (the service checks no owner). The binder's mutex is never held across a call of the service or of the
// Gate, so a done that comes while its request's handler still runs (another thread, or the service calling back inside
// play_step) is kept and the handler answers it itself. Lock order: the Gate's turn (a request) -> the service's list -> the
// binder's mutex -> released. A done answers the Gate under the list, so that answer must not wait for the turn: an action's
// takes the Gate's results lock alone (Gate::complete).
// Limits: a step still unfinished after the Gate's result keep time (10 minutes: a long hold) reads UNCERTAIN; the hold
// itself stays down until its release, which still finds it and ends it.
#pragma once

#include <atomic>
#include <cstdint>
#include <cstdio>
#include <map>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

#include "../gate_actions.h"
#include "services/kiln_client_game_input.h"

namespace kiln::clientgate::input {

namespace act = kiln::gate::actions;

// the schema's enum names, in the service's numbers
inline constexpr const char* kSteps[] = {"press", "hold", "release", "select", "selectAmmo"};  // KILN_GAME_STEP_PRESS + i
inline constexpr uint32_t kStepCount = sizeof kSteps / sizeof *kSteps;
static_assert(KILN_GAME_STEP_PRESS + kStepCount - 1 == KILN_GAME_STEP_SELECT_AMMO, "one name per step");
inline constexpr const char* kActions[] = {"primaryAttack", "secondaryAttack", "block", "dodge", "jump",
                                           "interact",      "sneak",           "sprint", "special",
                                           nullptr,         "secondaryButton"};  // KILN_GAME_ACTION_*; 9 has no name here
static_assert(sizeof kActions / sizeof *kActions == KILN_GAME_ACTION_COUNT, "one name per action");

struct Request {
    KilnGameInputStep step{};
    bool unfocused = false;
};

inline bool step_from_args(const act::Args& a, Request* out, std::string* why) {
    auto bad = [&](const std::string& w) {
        if (why) *why = "gate:range: input: " + w;
        return false;
    };
    *out = Request{};
    KilnGameInputStep& st = out->step;
    st.size = sizeof st;
    const std::string step = a.text("step");
    for (uint32_t i = 0; i < kStepCount; ++i)
        if (step == kSteps[i]) st.kind = KILN_GAME_STEP_PRESS + i;
    if (!st.kind) return bad("\"step\" is needed (press, hold, release, select or selectAmmo)");
    const bool select = st.kind == KILN_GAME_STEP_SELECT || st.kind == KILN_GAME_STEP_SELECT_AMMO;
    const bool dx = a.has("directionX"), dy = a.has("directionY");
    if (dx != dy) return bad("directionX and directionY come together (the movement stick)");
    if (dx && (select || st.kind == KILN_GAME_STEP_RELEASE)) return bad("a direction is a press's or a hold's");
    if (a.has("samples") && st.kind != KILN_GAME_STEP_PRESS) return bad("\"samples\" is a press's");
    if (select) {
        if (a.has("action")) return bad("a " + step + " takes no \"action\" (a selection is its own input)");
        if (!a.has("slot")) return bad("\"slot\" is needed for a " + step);
        const int64_t slot = a.integer("slot");
        const bool relative = a.flag("relative");
        if (relative && slot == 0) return bad("a relative " + step + "'s slot is a step (+1, -1, ...), not 0");
        if (!relative && slot < 0) return bad("\"slot\" is 0..127 (a step only with relative)");
        st.slot = static_cast<int32_t>(slot);
        if (relative) st.flags |= KILN_GAME_STEP_RELATIVE;
    } else {
        if (a.has("slot") || a.has("relative")) return bad("\"slot\" and \"relative\" are a select's or a selectAmmo's");
        const std::string action = a.text("action");
        st.action = KILN_GAME_ACTION_COUNT;
        for (uint32_t i = 0; i < KILN_GAME_ACTION_COUNT; ++i)
            if (kActions[i] && action == kActions[i]) st.action = i;
        if (st.action == KILN_GAME_ACTION_COUNT) return bad("\"action\" is needed for a " + step);
        if (st.kind == KILN_GAME_STEP_PRESS) st.samples = static_cast<uint32_t>(a.integer("samples", 1));
        if (dx) {
            st.flags |= KILN_GAME_STEP_STICK;
            st.stick_x = static_cast<float>(a.number("directionX"));
            st.stick_y = static_cast<float>(a.number("directionY"));
        }
    }
    out->unfocused = a.flag("whileUnfocused");
    return true;
}

// GameInputResult's words for a refusal (Kiln.Client GameInput.cs), with the gate of the sample that decided it
inline const char* refusal_words(uint32_t reason, uint32_t gate) {
    switch (reason) {
        case KILN_GAME_REFUSED_GATE:
            switch (gate) {
                case KILN_GAME_INPUT_GATE_NOT_PLAYING: return "no world is in play";
                case KILN_GAME_INPUT_GATE_GAME_MENU: return "a game screen has the input";
                case KILN_GAME_INPUT_GATE_KILN_UI: return "Kiln's UI has the input";
                case KILN_GAME_INPUT_GATE_UNFOCUSED: return "the game window is not in the foreground";
                default: return "the game's screen state is not known here";
            }
        case KILN_GAME_REFUSED_SKIPPED: return "the game skipped its input writer for a sample of it";
        case KILN_GAME_REFUSED_CHANGED: return "the game did not get what the step asked for (the record changed, or another player kept the action down)";
        case KILN_GAME_REFUSED_NO_PLAYER: return "no local player in a live client world";
        case KILN_GAME_REFUSED_WORLD_ENDED: return "the client world ended";
        case KILN_GAME_REFUSED_ENDED: return "its play ended first";
        case KILN_GAME_REFUSED_UNSUPPORTED: return "not on this game build";
        case KILN_GAME_REFUSED_BLOCKED: return "a hold (Kiln.ToolInput) keeps it from the game";
        case KILN_GAME_REFUSED_DOWN: return "the calling mod holds the action down already";
        case KILN_GAME_REFUSED_NOT_DOWN: return "the calling mod does not hold the action down";
        default: return "the game's input record could not be read or written";
    }
}

inline std::string receipt_of(const KilnGameInputResult& r) {
    char b[192];
    std::snprintf(b, sizeof b, "{\"samples\":%u,\"unchecked\":%s,\"firstSequence\":%llu,\"lastSequence\":%llu}", r.samples,
                  (r.flags & KILN_GAME_RESULT_UNCHECKED) ? "true" : "false", static_cast<unsigned long long>(r.first_sequence),
                  static_cast<unsigned long long>(r.last_sequence));
    return b;
}

// What the Gate is told about one step.
struct Answer {
    uint32_t outcome = KILN_GATE_APPLIED;
    std::string receipt, reason;
};
inline Answer answer_of(const KilnGameInputResult& r) {
    Answer a;
    a.receipt = receipt_of(r);
    if (r.status == KILN_GAME_RESULT_ACCEPTED) return a;
    a.outcome = KILN_GATE_REFUSED;
    a.reason = std::string(r.reason == KILN_GAME_REFUSED_UNSUPPORTED ? "gate:unavailable: input: " : "gate:refused: input: ") +
               refusal_words(r.reason, r.gate);
    return a;
}

class Plays {
public:
    // kiln.client.game_input's play functions (production: the service's own, without the public table's record; the
    // Gate's dispatch records each request once)
    struct Service {
        KilnResult (*play)(KilnOwner owner, uint32_t flags, KilnGameInputDoneFn done, KilnHandle* out) = nullptr;
        KilnResult (*play_step)(KilnHandle play, const KilnGameInputStep* step, void* user, KilnGameInputResult* out) = nullptr;
        KilnResult (*unsubscribe)(KilnHandle handle) = nullptr;
        bool (*owner_alive)(KilnOwner owner) = nullptr;
    };
    // table: the kind's actions (Table::complete records and answers); gate: kiln.internal.gate now (null: none)
    Plays(const Service& s, act::Table* table, const KilnGateInternalApi* (*gate)()) : svc_(s), table_(table), gate_(gate) {
        self().store(this, std::memory_order_release);
    }
    ~Plays() {
        Plays* me = this;
        self().compare_exchange_strong(me, nullptr, std::memory_order_acq_rel);
    }
    Plays(const Plays&) = delete;
    Plays& operator=(const Plays&) = delete;

    // the Gate's handler of localPlayer.input (Table::on(k..ActInput, &Plays::handler, plays))
    static void handler(void* user, act::Call& c) { static_cast<Plays*>(user)->request(c); }

    void request(act::Call& c) {
        Request q;
        std::string why;
        if (!step_from_args(c.args, &q, &why)) return c.refuse(why);
        if (!svc_.owner_alive) return c.refuse(play_error(KILN_ERR_UNAVAILABLE));
        const KilnOwner owner = c.w.owner;
        const bool release = q.step.kind == KILN_GAME_STEP_RELEASE;
        for (int attempt = 0; attempt < 2; ++attempt) {
            KilnHandle play = 0;
            uint64_t id = 0, hold_id = 0;
            {
                std::lock_guard l(mu_);
                if (release) {
                    Open* hold = held_locked(owner, q.step.action);
                    if (!hold)
                        return c.refuse(std::string("gate:refused: input: ") + refusal_words(KILN_GAME_REFUSED_NOT_DOWN, 0) +
                                        " through the Gate (a release ends the calling mod's own hold of the action)");
                    play = hold->play;
                    hold->release_queued = true;
                    hold_id = hold->id;
                } else {
                    auto it = plays_.find({owner, q.unfocused});
                    if (it != plays_.end()) {
                        play = it->second.handle;
                        const uint32_t need = 1 + (q.step.kind == KILN_GAME_STEP_HOLD ? 1u : 0u);
                        if (it->second.open + reserved_locked(play) + need > KILN_GAME_PLAY_MAX_STEPS)
                            return c.refuse("gate:queue_full: input: the calling mod's play keeps " +
                                            std::to_string(KILN_GAME_PLAY_MAX_STEPS) +
                                            " unfinished steps, one of them kept for each hold's release; a result frees one");
                    }
                }
                if (play) id = add_locked(c, play, q.step, hold_id);
            }
            if (!play) {  // the owner's first request of this kind: its play (outside the binder's mutex)
                KilnHandle made = 0;
                const KilnResult rc = svc_.play ? svc_.play(owner, q.unfocused ? static_cast<uint32_t>(KILN_GAME_INPUT_WHILE_UNFOCUSED) : 0u, &s_done, &made)
                                                : KILN_ERR_UNAVAILABLE;
                if (rc == KILN_ERR_REVOKED) return c.drop(revoked().reason);
                if (rc != KILN_OK) return c.refuse(play_error(rc));
                KilnHandle extra = 0;
                {
                    std::lock_guard l(mu_);
                    auto [it, fresh] = plays_.try_emplace({owner, q.unfocused}, PlayRef{made, 0});
                    if (!fresh) extra = made;  // another thread made it first: one play per (owner, whileUnfocused)
                    play = it->second.handle;
                    id = add_locked(c, play, q.step, 0);
                }
                if (extra && svc_.unsubscribe) svc_.unsubscribe(extra);
            }
            KilnGameInputResult now{};
            now.size = sizeof now;
            // Retirement may have run between the service's owner check and insertion of its play.
            // Once both lists know the play, either this check or the retiring observer sees it.
            const KilnResult rc = !svc_.owner_alive(owner) ? KILN_ERR_REVOKED
                                : svc_.play_step ? svc_.play_step(play, &q.step, token(id), &now) : KILN_ERR_UNAVAILABLE;
            if (rc == KILN_ERR_NOT_FOUND && attempt == 0) {  // its play ended under it (unsubscribed elsewhere): a new one, once
                forget_play(play, id);
                continue;
            }
            Answer early;
            bool decided = false;
            KilnHandle close = 0;
            {
                std::lock_guard l(mu_);
                auto it = open_.find(id);
                // forget_play on another thread took it (its play ended under it)
                if (it == open_.end()) return c.refuse("gate:refused: input: its play ended first");
                if (rc != KILN_OK || now.status != KILN_GAME_RESULT_QUEUED) {
                    // never queued: a release gives its hold's kept step back
                    if (auto h = open_.find(it->second.hold); h != open_.end()) h->second.release_queued = false;
                    close = erase_locked(it);
                } else if (it->second.decided) {  // its done came before this answer (reentrant or another thread)
                    early = std::move(it->second.early);
                    decided = true;
                    close = erase_locked(it);
                } else {
                    c.pending_id = id;
                    c.pending_recorded = [](void* user, uint64_t pending) { static_cast<Plays*>(user)->done(pending, nullptr); };
                }
            }
            if (close && svc_.unsubscribe) svc_.unsubscribe(close);
            if (rc == KILN_ERR_REVOKED) return c.drop(revoked().reason);
            if (rc != KILN_OK) return c.refuse(step_error(rc));
            if (now.status == KILN_GAME_RESULT_REFUSED) return answer(c, answer_of(now));
            if (decided) return answer(c, early);
            return c.pending();
        }
        c.refuse("gate:refused: input: its play ended first");
    }

    // a revoked owner (kiln.hooks' owner-retiring, before the service ends its plays without a done)
    void owner_gone(KilnOwner owner) {
        std::vector<Open> gone;
        {
            std::lock_guard l(mu_);
            for (auto it = open_.begin(); it != open_.end();) {
                if (it->second.owner != owner) { ++it; continue; }
                if (it->second.in_handler) {  // its handler answers it
                    it->second.decided = true;
                    it->second.early = revoked();
                    ++it;
                    continue;
                }
                gone.push_back(it->second);
                it = open_.erase(it);
            }
            for (auto it = plays_.begin(); it != plays_.end();)
                it = it->first.first == owner ? plays_.erase(it) : std::next(it);
        }
        for (const Open& o : gone) complete(o, revoked());
    }

    // tests and kiln.caps
    size_t open() const {
        std::lock_guard l(mu_);
        return open_.size();
    }
    size_t plays() const {
        std::lock_guard l(mu_);
        return plays_.size();
    }

private:
    struct Open {
        uint64_t id = 0, hold = 0;  // the binder's id; a release: its hold's
        uint64_t ticket = 0, step = 0;
        uint32_t index = 0;
        KilnOwner owner = 0;
        KilnGateKey key{};
        KilnHandle play = 0;
        uint32_t kind = 0, action = 0;
        bool release_queued = false;  // a hold: its release is queued (its kept step is taken)
        bool in_handler = true;       // the request's handler has not answered yet
        bool decided = false;         // ... and its result came first: early
        Answer early;
    };
    struct PlayRef {
        KilnHandle handle = 0;
        uint32_t open = 0;  // the binder's unfinished steps on it (all of the play's: no one else has its handle)
    };

    static std::atomic<Plays*>& self() {
        static std::atomic<Plays*> p{nullptr};
        return p;
    }
    static void* token(uint64_t id) { return reinterpret_cast<void*>(static_cast<uintptr_t>(id)); }
    static Answer revoked() { return Answer{KILN_GATE_DROPPED, {}, "gate:revoked: its owner was revoked"}; }

    static std::string play_error(KilnResult rc) {
        switch (rc) {
            case KILN_ERR_UNAVAILABLE: return "gate:unavailable: input: game input is off here (row client.game_input: a server, this game build, or its hooks)";
            case KILN_ERR_BUFFER_TOO_SMALL: return "gate:queue_full: input: kiln.client.game_input keeps 64 subscriptions, players and plays together, and has them";
            default: return "gate:refused: input: kiln.client.game_input did not make a play (" + std::to_string(rc) + ")";
        }
    }
    static std::string step_error(KilnResult rc) {
        switch (rc) {
            case KILN_ERR_UNAVAILABLE: return "gate:unavailable: input: game input is off here (row client.game_input)";
            case KILN_ERR_BUFFER_TOO_SMALL: return "gate:queue_full: input: the play keeps 16 unfinished steps";
            case KILN_ERR_INVALID_ARGUMENT: return "gate:range: input: kiln.client.game_input refused the step";
            default: return "gate:refused: input: its play ended first";
        }
    }

    Open* held_locked(KilnOwner owner, uint32_t action) {
        for (auto& [id, o] : open_)
            if (o.owner == owner && o.kind == KILN_GAME_STEP_HOLD && o.action == action && !o.release_queued) return &o;
        return nullptr;
    }
    uint32_t reserved_locked(KilnHandle play) const {
        uint32_t n = 0;
        for (const auto& [id, o] : open_) n += o.play == play && o.kind == KILN_GAME_STEP_HOLD && !o.release_queued;
        return n;
    }
    uint64_t add_locked(const act::Call& c, KilnHandle play, const KilnGameInputStep& st, uint64_t hold) {
        const uint64_t id = ++next_;
        Open& o = open_[id];
        o.id = id;
        o.hold = hold;
        o.ticket = c.w.ticket;
        o.step = c.w.step;
        o.index = c.index;
        o.owner = c.w.owner;
        o.key = c.key;
        o.play = play;
        o.kind = st.kind;
        o.action = st.action;
        for (auto& [k, p] : plays_)
            if (p.handle == play) ++p.open;
        return id;
    }
    // takes a step out; the play to end when it was its last (its PlayRef goes with it). A decided release keeps its hold's
    // step taken: the hold is decided at the same sample, and a later release of it finds no hold.
    KilnHandle erase_locked(std::map<uint64_t, Open>::iterator it) {
        const KilnHandle play = it->second.play;
        open_.erase(it);
        for (auto p = plays_.begin(); p != plays_.end(); ++p)
            if (p->second.handle == play) {
                if (p->second.open) --p->second.open;
                if (p->second.open) return 0;
                plays_.erase(p);
                return play;
            }
        return 0;
    }
    // a play the service no longer knows: its open steps are answered (their dones never come) and it is forgotten
    void forget_play(KilnHandle play, uint64_t keep) {
        std::vector<Open> gone;
        {
            std::lock_guard l(mu_);
            for (auto it = open_.begin(); it != open_.end();) {
                if (it->second.play != play) { ++it; continue; }
                if (it->first != keep && !it->second.in_handler) gone.push_back(it->second);
                it = open_.erase(it);
            }
            for (auto it = plays_.begin(); it != plays_.end();)
                it = it->second.handle == play ? plays_.erase(it) : std::next(it);
        }
        for (const Open& o : gone) complete(o, Answer{KILN_GATE_REFUSED, {}, "gate:refused: input: its play ended first"});
    }

    void answer(act::Call& c, const Answer& a) {
        if (a.outcome == KILN_GATE_APPLIED) return c.applied(a.receipt);
        c.receipt = a.receipt;
        a.outcome == KILN_GATE_DROPPED ? c.drop(a.reason) : c.refuse(a.reason);
    }
    void complete(const Open& o, const Answer& a) {
        const KilnGateInternalApi* g = gate_ ? gate_() : nullptr;
        // NOT_FOUND: the Gate let it go first (its result keep time: UNCERTAIN) or the owner's result is gone; nothing to do
        if (table_ && g) table_->complete(g, o.ticket, o.index, o.owner, o.key, o.step, a.outcome, a.receipt, a.reason);
    }

    // Service callbacks can arrive while the handler or Table::record is still running.
    // A null result marks publication of the pending record and releases any early answer.
    static void KILN_CALL s_done(const KilnGameInputResult* r, void* user) {
        Plays* me = self().load(std::memory_order_acquire);
        if (me && r) me->done(static_cast<uint64_t>(reinterpret_cast<uintptr_t>(user)), r);
    }
    void done(uint64_t id, const KilnGameInputResult* r) {
        Open o;
        KilnHandle close = 0;
        {
            std::lock_guard l(mu_);
            auto it = open_.find(id);
            if (it == open_.end()) return;  // answered already (owner_gone)
            Open& step = it->second;
            if (!r) {
                step.in_handler = false;
                if (!step.decided) return;
            } else if (step.in_handler) {
                if (!step.decided) step.early = answer_of(*r);
                step.decided = true;
                return;
            }
            o = std::move(step);
            close = erase_locked(it);
        }
        // from inside the service's callback: an unsubscribe marks it, the dispatch drops it after this call
        if (close && svc_.unsubscribe) svc_.unsubscribe(close);
        complete(o, r ? answer_of(*r) : o.early);
    }

    Service svc_;
    act::Table* table_;
    const KilnGateInternalApi* (*gate_)();
    mutable std::mutex mu_;
    std::map<uint64_t, Open> open_;
    std::map<std::pair<KilnOwner, bool>, PlayRef> plays_;
    uint64_t next_ = 0;
};

}  // namespace kiln::clientgate::input
