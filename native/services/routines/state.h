// SPDX-License-Identifier: MIT
// kiln.routines: the assignments of the running world and the queue of changes to them (the tick thread's side).
// Changes are queued by the table's calls, committed in order at the next Pre, and each completed once on that step's
// Post. No game and no Windows in here: routines.cpp feeds it the world, tests/ run it on the host.
#pragma once
#include <array>
#include <cstdint>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <string_view>
#include <tuple>
#include <utility>
#include <vector>

#include "engine.h"
#include "surface.h"
#include "services/kiln_routines.h"

namespace kroutines {

// The hold flags this kiln.routines takes (since 0.2.0-dev.31.33; the table's hold_flags; GET_UP and NO_ROAM since 0.2.0-dev.32.3).
constexpr uint32_t kHoldFlags = KILN_ROUTINES_HOLD_SKIP_WORKER | KILN_ROUTINES_HOLD_GET_UP | KILN_ROUTINES_HOLD_NO_ROAM |
                                KILN_ROUTINES_HOLD_KEEP_HOME | KILN_ROUTINES_HOLD_PASSIVE | KILN_ROUTINES_HOLD_REST_WORKER;
// The flags that need the sigdb feature routines.keep_home (since 0.2.0-dev.32.3): without it hold_flags leaves them out.
constexpr uint32_t kKeepHomeFlags = KILN_ROUTINES_HOLD_KEEP_HOME | KILN_ROUTINES_HOLD_PASSIVE;
// The flag that needs the sigdb feature routines.rest_worker (since 1.0)
constexpr uint32_t kRestFlags = KILN_ROUTINES_HOLD_REST_WORKER;
// Since 1.0: a hold that lets the worker rest. SKIP_WORKER beside it wins: then the worker does not run at all.
constexpr bool resting(uint32_t flags) noexcept {
    return (flags & (KILN_ROUTINES_HOLD_REST_WORKER | KILN_ROUTINES_HOLD_SKIP_WORKER)) == KILN_ROUTINES_HOLD_REST_WORKER;
}

struct Completion {
    KilnOwner owner = 0;  // whose call it was: a revoked owner is never called back
    KilnRoutineDone done = nullptr;
    void* user = nullptr;
    uint64_t ticket = 0;
    bool ok = false;
    uint32_t code = KILN_ROUTINE_OK;
    std::string reason;
    uint32_t npc_id = 0;
    uint64_t revision = 0;
};

// Where a villager's DynamicActiveNpcState is in the server world now: its address, 0 when the villager is not there
// (or more than one entity has that NpcId: then nobody can say which one the plan means).
using Resolver = std::function<uintptr_t(uint32_t npc_id)>;

// Since 1.0 (travel): where the server has a villager now, read on the tick thread between steps: his position (the
// entity's own transform), his TeleportCount (-1: not readable) and his home (ActiveNpcStateSaved.spawnPosition). False:
// not readable now (then nothing is judged).
struct Fix {
    float pos[3] = {};
    int32_t teleports = -1;
    bool has_home = false;
    float home[3] = {};
    KilnEntity entity = 0;
    uint32_t generation = 0;
    uint64_t session = 0;
    int32_t minute = -1;
    Surface (*surface)(KilnOwner, const float*, const float*) = nullptr;
};
using Locator = std::function<bool(uint32_t npc_id, Fix& out)>;

// Since 1.0: a villager as the server world has him, read on the tick thread between steps and never through his worker: a
// brain drives him with his SteeringAgent taken, and the game calls the worker only for villagers who have one.
struct Stance {
    uint64_t body = 0;     // which entity he is, with its generation in the upper half (0: not known in this look)
    bool called = false;   // he has what his worker's program asks for: the game calls it for him in this step
    bool idle = false;     // the game's Idle
    bool talking = false;  // a talk with a player: turning to them, greeting, playing a conversation
};
using Looker = std::function<bool(uint32_t npc_id, Stance& out)>;  // false: he is not in the world, or not readable
using Command = std::array<uint8_t, commands::kSize>;  // since 1.0: an NpcCommandEvent as the game sent it

// Since 1.0: a place is at the villager's feet when it is within `radius_mm` across and `height_mm` up or down (the
// plan's window: the mod's own measure).
bool at_place(const float pos[3], const float place[3], int32_t radius_mm, int32_t height_mm) noexcept;

class Book {
public:
    explicit Book(Engine& engine) : engine_(engine) {}

    // ---- the table's calls (tick thread). KILN_OK gives a ticket; anything else changed nothing. ----
    KilnResult assign(KilnOwner owner, uint32_t npc_id, std::string_view plan_json, KilnRoutineDone done, void* user,
                      uint64_t* ticket, std::string* problem = nullptr);
    KilnResult remove(KilnOwner owner, uint32_t npc_id, KilnRoutineDone done, void* user, uint64_t* ticket);
    KilnResult resume(KilnOwner owner, uint32_t npc_id, KilnRoutineDone done, void* user, uint64_t* ticket);
    // since dev.31: a saved assignment bound again at its saved revision (Kiln.Blocks at world-ready), and the floor of
    // the world's revisions
    KilnResult restore(KilnOwner owner, uint32_t npc_id, std::string_view plan_json, uint64_t revision, bool suspended,
                       std::string_view reason, KilnRoutineDone done, void* user, uint64_t* ticket, std::string* problem = nullptr);
    void set_revision_floor(uint64_t floor) { if (floor > revision_) revision_ = floor; }
    // since dev.31: Kiln.Blocks names the owner a mod's calls come with. A mod's routines follow its claimed owner (they
    // move to it from an earlier owner of the mod); a claimed owner's plans must be its mod's, and another owner cannot
    // take the mod's plans. Tick thread.
    void claim(KilnOwner owner, std::string_view mod);
    bool inspect(uint32_t npc_id, std::string& json, const Locator* current = nullptr) const;
    void revoke_owner(KilnOwner owner);  // any thread
    // since 0.2.0-dev.31.33: Kiln's holds (kiln_routines.h, Holds). Tick thread; they take effect at the next Pre.
    KilnResult hold(KilnOwner owner, uint32_t npc_id, uint32_t flags);
    KilnResult release(KilnOwner owner, uint32_t npc_id);
    bool held(uint32_t npc_id) const { return holds_.count(npc_id) != 0; }
    // since 0.2.0-dev.31.33: the hold's flags (0 when not held)
    uint32_t hold_flags(uint32_t npc_id) const {
        auto it = holds_.find(npc_id);
        return it == holds_.end() ? 0u : it->second.flags;
    }
    size_t holding() const { return holds_.size(); }
    // since 0.2.0-dev.32.3: the flags hold takes on this build (kHoldFlags, without kKeepHomeFlags when routines.keep_home
    // is off), and the keep-home tails left by released holds
    void set_hold_flags(uint32_t flags) { hold_flags_.store(flags & kHoldFlags, std::memory_order_relaxed); }
    uint32_t hold_flags_taken() const { return hold_flags_.load(std::memory_order_relaxed); }
    // since 1.0: KILN_OK while a REST_WORKER hold's worker rested in the last step and nothing taken since wakes it
    // (kiln_routines.h, worker_rests)
    KilnResult worker_rests(uint32_t npc_id) const;
    // since 1.0: how the book sees a villager whose worker is not called (none: such a villager is not at rest)
    void set_looker(Looker look) { look_ = std::move(look); }
    // since 1.0: the book wants the commands of the next step (post): somebody rests, or his worker is not back yet
    bool attending() const { return !away_.empty(); }
    // since 1.0: how many commands wait for his worker
    uint32_t kept(uint32_t npc_id) const {
        auto it = away_.find(npc_id);
        return it == away_.end() || !it->second.kept ? 0u : it->second.kept->count;
    }
    // since 1.0: the villagers who got more commands than are kept while their worker was away, each told once a stay
    std::vector<uint32_t> take_overrun() { return std::exchange(overrun_, {}); }
    bool tailing(uint32_t npc_id) const { return tails_.count(npc_id) != 0; }
    size_t tails() const { return tails_.size(); }

    // ---- since 1.0: travel and jobs (kiln_routines.h, Travel). Tick thread; they take effect at the next Pre. ----
    // A place the calling owner's mod names for the villager: set (a position), unset with why (place->why), or gone
    // (place null). KILN_ERR_INVALID_ARGUMENT: owner, npc_id or name missing, an owner no mod is bound to (claim_mod or an
    // assign first), a name that is not local, a position that is not finite or is (0, 0, 0), an unknown why.
    KilnResult set_place(KilnOwner owner, uint32_t npc_id, std::string_view name, const KilnRoutinePlace* place, std::string* problem = nullptr);
    // The result of the job the villager works now (`invocation` from its task events): why 0 done, else a
    // KILN_ROUTINE_WHY_* of a failure. KILN_ERR_NOT_FOUND: that job is not at work now (it ended, or never was);
    // KILN_ERR_INVALID_ARGUMENT: another owner's routine, or an unknown why.
    KilnResult settle_job(KilnOwner owner, uint32_t npc_id, uint64_t invocation, uint32_t why);
    size_t places() const { return places_.size(); }
    bool travelling() const;
    // whether goTo and job tasks serve (travel_flags); off: a plan with one is KILN_ERR_UNAVAILABLE at assign and restore
    void set_travel(bool on) { travel_ = on; }

    // ---- the step (tick thread) ----
    // Pre: revoked owners go, the queue commits in order, and the hooks get this step's list of villagers. `saved`
    // (since 0.2.0-dev.32.3): where a villager's ActiveNpcStateSaved is, for the binds that keep his home (none: no keeping).
    // `locate` (since 1.0): where the server has a villager, for travel tasks' arrivals (none: nothing arrives).
    // Commit requests before the host runs. Publish travel after the host has refreshed its targets and seats.
    // Returns true when at least one travel binding needs that refresh.
    bool commit(const Resolver& where, const Resolver* saved, const Locator* locate);
    void publish(uint64_t step, const Locator* locate);
    // Post: what the workers reported becomes task events, and a manual command a worker saw suspends the routine.
    // Then take_completions() and take_events(). `sent` (since 1.0): the NpcCommandEvents this step's programs read, in
    // their order.
    void post(const std::vector<Command>& sent = {});
    // The world stops: what is queued completes with WorldStopped, every assignment says goodbye with teardown events,
    // and nothing of the world is kept.
    void stop();

    std::vector<Completion> take_completions();
    std::vector<std::string> take_events();

    size_t queued() const { return queue_.size(); }
    size_t assigned() const { return assignments_.size(); }
    uint64_t revision() const { return revision_; }
    uint64_t dropped_task_events() const { return dropped_; }

private:
    enum class Op : uint8_t { Assign, Remove, Resume, Restore };
    struct Change {
        uint64_t ticket;
        Op op;
        KilnOwner owner;
        uint32_t npc_id;
        std::shared_ptr<const Plan> plan;
        KilnRoutineDone done;
        void* user;
        // Restore only
        uint64_t revision = 0;
        bool suspended = false;
        std::string reason;
    };
    struct Assignment {
        KilnOwner owner = 0;
        std::shared_ptr<const Plan> plan;
        uint64_t revision = 0;
        bool suspended = false;
        bool present = false;
        bool resumed = false;  // the owner's Resume was made at this Pre (cleared once this step's list is out)
        bool was_held = false;  // manual steering could still have an order in flight from the previous step
        std::string suspend_reason;
        std::unique_ptr<Runtime> runtime = std::make_unique<Runtime>();
        // since 1.0: where Pre last saw him while a travel task ran (a teleport's length)
        float seen[3] = {};
        bool has_seen = false;
        KilnEntity entity = 0;
        uint32_t generation = 0;
        uint64_t session = 0;
        bool same_worker(const Fix& f) const {
            return f.entity == entity && f.session == session && f.generation == generation;
        }
        bool landed = false;
        float landing[3] = {};  // the jump belongs to the actor, even when a window or assignment changes
    };

    KilnResult enqueue(Op op, KilnOwner owner, uint32_t npc_id, std::shared_ptr<const Plan> plan, KilnRoutineDone done, void* user,
                       uint64_t* ticket);
    void complete(const Change& c, bool ok, uint32_t code, std::string reason, uint64_t revision);
    std::string snapshot(uint32_t npc_id, const Assignment& a, const char* state_override = nullptr) const;
    void assignment_event(const std::string& before, const std::string& after, std::string_view reason, bool teardown);
    void task_event(uint32_t npc_id, const Assignment& a, const TaskEvent& e, bool teardown);
    // closes a running task from the tick thread (the plan is replaced, removed, the world stops)
    void close_task(uint32_t npc_id, Assignment& a, Reason why, bool teardown);
    uint64_t drop(uint32_t npc_id, std::string_view reason);
    void drain(uint32_t npc_id, Assignment& a);
    void release_revoked();
    // a held villager's routine is suspended as by a manual command (at the Pre that first sees the hold)
    void suspend_for_hold(uint32_t npc_id, Assignment& a);
    void drop_tail(uint32_t npc_id);  // since 0.2.0-dev.32.3
    void release_travel(uint32_t npc_id, Assignment& a);
    // since 1.0: travel
    struct PlaceEntry {
        bool set = false;
        float pos[3] = {};
        uint32_t serial = 0;
        Reason refusal = Reason::PlaceMissing;
    };
    using PlaceKey = std::tuple<std::string, uint32_t, std::string>;  // (mod, npc, name)
    std::map<PlaceKey, PlaceEntry> places_;
    uint32_t place_serial_ = 0;
    struct Settle {
        KilnOwner owner;
        uint32_t npc_id;
        uint64_t invocation;
        uint32_t why;
    };
    std::vector<Settle> settles_;
    std::vector<Bind> pending_;  // holds and non-travel bindings fixed before the host Pre
    std::vector<size_t> travel_slots_;
    size_t due_ = 0;  // only settlements queued before this Pre
    PlaceEntry current_place(uint32_t npc, const Assignment& a, const Window& w) const;
    bool travel_ = true;
    void judge(uint32_t npc_id, Assignment& a, const Fix* fix);
    bool work_current(uint32_t npc, const Assignment& a, const Locator& locate) const;
    std::vector<Place> places_for(uint32_t npc_id, const Assignment& a, const Fix* fix) const;
    void drop_places(const std::string& mod);

    struct Hold {
        KilnOwner owner = 0;
        uint32_t flags = 0;  // KILN_ROUTINES_HOLD_* (since 0.2.0-dev.31.33)
        bool rested = false;  // since 1.0: he was at rest in the step Post saw last
        std::unique_ptr<Runtime> runtime = std::make_unique<Runtime>();  // the hooks' bookkeeping; never an event
    };
    std::map<uint32_t, Hold> holds_;
    // since 1.0: each villager with a resting hold, and each who had one until his worker is back and has what was kept for
    // him. A hold that ends (its mod gone, its brain threw) leaves him here: his SteeringAgent takes some steps to return
    struct Away {
        uint64_t body = 0;
        bool out = false;  // this step's Pre saw that the game does not call his worker
        bool told = false;
        std::shared_ptr<Kept> kept;  // null until the first
    };
    std::map<uint32_t, Away> away_;
    Looker look_;
    std::vector<uint32_t> overrun_;
    void attend(std::vector<Bind>& binds, const Resolver& where);
    void hear(const std::vector<Command>& sent);
    bool still_rests(uint32_t npc_id, const Away& a) const;
    // since 0.2.0-dev.32.3: a released KEEP_HOME hold's tail: the hooks keep his home (the game decides everything else)
    // until an update with a player near leaves it alone, so the game's way home can still take him home
    struct Tail {
        KilnOwner owner = 0;
        std::unique_ptr<Runtime> runtime;
        KilnEntity entity = 0;
        uint32_t generation = 0;
        uint64_t session = 0;
    };
    std::map<uint32_t, Tail> tails_;
    std::atomic<uint32_t> hold_flags_{kHoldFlags};  // queried on any thread; a context mismatch lowers it in Post
    // runtimes of released holds that a published list may still name (freed two Pres later)
    std::vector<std::unique_ptr<Runtime>> retired_holds_, retired_holds_older_;

    Engine& engine_;
    std::vector<Change> queue_;
    std::map<uint32_t, Assignment> assignments_;
    std::map<KilnOwner, std::string> owner_mod_;
    std::map<std::string, KilnOwner> mod_owner_;
    std::vector<Completion> completions_;
    std::vector<std::string> events_;
    uint64_t tickets_ = 0, revision_ = 0, dropped_ = 0;

    mutable std::mutex revoke_mu_;
    std::vector<KilnOwner> revoked_;
    std::set<KilnOwner> gone_;     // owners revoked and processed: never called back
    std::set<KilnOwner> claimed_;  // owners Kiln.Blocks named for their mod
};

}  // namespace kroutines
