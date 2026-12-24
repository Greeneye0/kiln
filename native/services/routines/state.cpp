// SPDX-License-Identifier: MIT
// kiln.routines: assignments, the change queue and the events. See state.h and kiln_routines.h (the contract).
#include "state.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <limits>
#include <utility>

namespace kroutines {

namespace {

void put_string(std::string& s, std::string_view v) {
    s += '"';
    for (char c : v) {
        if (c == '"' || c == '\\') s += '\\';
        if (static_cast<unsigned char>(c) >= 0x20) s += c;
    }
    s += '"';
}

void put_optional(std::string& s, std::string_view v) {
    if (v.empty()) s += "null";
    else put_string(s, v);
}

Reason why_reason(uint32_t why) {
    switch (why) {
        case KILN_ROUTINE_WHY_PLACE_MISSING: return Reason::PlaceMissing;
        case KILN_ROUTINE_WHY_TARGET_GONE: return Reason::TargetGone;
        case KILN_ROUTINE_WHY_STATION_BUSY: return Reason::StationBusy;
        case KILN_ROUTINE_WHY_NO_INGREDIENTS: return Reason::NoIngredients;
        case KILN_ROUTINE_WHY_NO_OUTPUT_SPACE: return Reason::NoOutputSpace;
        case KILN_ROUTINE_WHY_JOB_FAILED: return Reason::JobFailed;
        default: return Reason::None;
    }
}

double distance(const float a[3], const float b[3]) {
    const double dx = static_cast<double>(a[0]) - b[0], dy = static_cast<double>(a[1]) - b[1], dz = static_cast<double>(a[2]) - b[2];
    return std::sqrt(dx * dx + dy * dy + dz * dz);
}

bool local_name(std::string_view s) {
    if (s.empty()) return false;
    for (char c : s)
        if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '.')) return false;
    return true;
}

}  // namespace

bool at_place(const float pos[3], const float place[3], int32_t radius_mm, int32_t height_mm) noexcept {
    const double dx = static_cast<double>(pos[0]) - place[0], dz = static_cast<double>(pos[2]) - place[2];
    const double dy = static_cast<double>(pos[1]) - place[1];
    const double r = radius_mm / 1000.0, h = height_mm / 1000.0;
    return dx * dx + dz * dz <= r * r && std::fabs(dy) <= h;
}

KilnResult Book::enqueue(Op op, KilnOwner owner, uint32_t npc_id, std::shared_ptr<const Plan> plan, KilnRoutineDone done, void* user,
                         uint64_t* ticket) {
    if (ticket) *ticket = 0;
    if (!owner || !npc_id || !done || !ticket) return KILN_ERR_INVALID_ARGUMENT;
    // full: refused before anything changes, so no ticket, no completion and no event
    if (queue_.size() >= KILN_ROUTINES_MAX_QUEUED) return KILN_ERR_BUFFER_TOO_SMALL;
    *ticket = ++tickets_;
    queue_.push_back(Change{*ticket, op, owner, npc_id, std::move(plan), done, user, 0, false, {}});
    return KILN_OK;
}

KilnResult Book::assign(KilnOwner owner, uint32_t npc_id, std::string_view plan_json, KilnRoutineDone done, void* user, uint64_t* ticket,
                        std::string* problem) {
    if (ticket) *ticket = 0;
    std::string why;
    auto plan = std::make_shared<Plan>();
    if (!owner || !npc_id || !done || !ticket) why = "an owner, a villager, a callback and a place for the ticket are needed";
    else if (!parse_plan(plan_json, *plan, why)) {
    } else if (!travel_ && std::any_of(plan->windows.begin(), plan->windows.end(), [](const Window& w) { return travels(w.task); })) {
        // since 1.0: what this build cannot do is unavailable, not a wrong plan
        if (problem) *problem = "goTo and job tasks do not serve on this build (routines.anchors, routines.jobs say why)";
        return KILN_ERR_UNAVAILABLE;
    } else {
        release_revoked();
        // The owner's mod is the key's: the first plan binds it, and neither side of the binding moves while it lasts.
        auto bound = owner_mod_.find(owner);
        auto holder = mod_owner_.find(plan->mod);
        if (bound != owner_mod_.end() && bound->second != plan->mod)
            why = "the plan " + plan->key + " is not a plan of " + bound->second;
        else if (holder != mod_owner_.end() && holder->second != owner)
            why = "another owner assigns the plans of " + plan->mod;
    }
    if (!why.empty()) {
        if (problem) *problem = why;
        return KILN_ERR_INVALID_ARGUMENT;
    }
    const std::string mod = plan->mod;
    const KilnResult rc = enqueue(Op::Assign, owner, npc_id, std::move(plan), done, user, ticket);
    if (rc == KILN_OK) {
        owner_mod_[owner] = mod;
        mod_owner_[mod] = owner;
    }
    return rc;
}

KilnResult Book::restore(KilnOwner owner, uint32_t npc_id, std::string_view plan_json, uint64_t revision, bool suspended, std::string_view reason,
                         KilnRoutineDone done, void* user, uint64_t* ticket, std::string* problem) {
    if (ticket) *ticket = 0;
    if (!revision) {
        if (problem) *problem = "a restored assignment has its saved revision (not 0)";
        return KILN_ERR_INVALID_ARGUMENT;
    }
    // the same checks and the same queue as assign; then the change says what the saved row said
    const KilnResult rc = assign(owner, npc_id, plan_json, done, user, ticket, problem);
    if (rc != KILN_OK) return rc;
    Change& c = queue_.back();
    c.op = Op::Restore;
    c.revision = revision;
    c.suspended = suspended;
    c.reason = std::string(reason);
    return KILN_OK;
}

void Book::claim(KilnOwner owner, std::string_view mod) {
    if (!owner || mod.empty()) return;
    release_revoked();
    const std::string m(mod);
    claimed_.insert(owner);
    // a plan of another mod bound this owner before Kiln named it: that binding was only the plan's word
    if (auto b = owner_mod_.find(owner); b != owner_mod_.end() && b->second != m) {
        if (auto h = mod_owner_.find(b->second); h != mod_owner_.end() && h->second == owner) mod_owner_.erase(h);
    }
    // the mod's routines follow its claimed owner (a reload's new owner, or the code owner of a mod whose routines a
    // restart bound under its blocks owner)
    if (auto held = mod_owner_.find(m); held != mod_owner_.end() && held->second != owner) {
        const KilnOwner old = held->second;
        owner_mod_.erase(old);
        for (auto& [npc, a] : assignments_)
            if (a.owner == old) a.owner = owner;
    }
    owner_mod_[owner] = m;
    mod_owner_[m] = owner;
}

KilnResult Book::remove(KilnOwner owner, uint32_t npc_id, KilnRoutineDone done, void* user, uint64_t* ticket) {
    return enqueue(Op::Remove, owner, npc_id, nullptr, done, user, ticket);
}

KilnResult Book::resume(KilnOwner owner, uint32_t npc_id, KilnRoutineDone done, void* user, uint64_t* ticket) {
    return enqueue(Op::Resume, owner, npc_id, nullptr, done, user, ticket);
}

KilnResult Book::set_place(KilnOwner owner, uint32_t npc_id, std::string_view name, const KilnRoutinePlace* place, std::string* problem) {
    auto refuse = [&](const char* why) {
        if (problem) *problem = why;
        return KILN_ERR_INVALID_ARGUMENT;
    };
    if (!owner || !npc_id) return refuse("an owner and a villager are needed");
    if (!local_name(name)) return refuse("a place's name is a local name (letters, digits, '-', '_', '.')");
    release_revoked();
    auto bound = owner_mod_.find(owner);
    if (bound == owner_mod_.end()) return refuse("no mod is bound to the owner yet (claim_mod, or an assign, first)");
    PlaceKey key{bound->second, npc_id, std::string(name)};
    if (!place) {
        places_.erase(key);
        return KILN_OK;
    }
    if (place->size < sizeof(KilnRoutinePlace)) return refuse("a KilnRoutinePlace of another size");
    if (place->reserved) return refuse("reserved must be zero");
    PlaceEntry next;
    if (place->why == KILN_ROUTINE_WHY_NONE) {
        const float* p = place->position;
        if (!std::isfinite(p[0]) || !std::isfinite(p[1]) || !std::isfinite(p[2])) return refuse("a place's position is not finite");
        // the game's walk reads a point within FLT_EPSILON of (0, 0, 0) as no point at all (S 0x47680)
        constexpr float eps = std::numeric_limits<float>::epsilon();
        if (std::fabs(p[0]) <= eps && std::fabs(p[1]) <= eps && std::fabs(p[2]) <= eps) return refuse("the game reads (0, 0, 0) as no point");
        next.set = true;
        std::memcpy(next.pos, p, sizeof next.pos);
    } else {
        next.refusal = why_reason(place->why);
        if (next.refusal == Reason::None || next.refusal == Reason::JobFailed) return refuse("an unknown why for a place");
    }
    auto it = places_.find(key);
    if (it != places_.end() && it->second.set == next.set && it->second.refusal == next.refusal &&
        (!next.set || std::memcmp(it->second.pos, next.pos, sizeof next.pos) == 0))
        return KILN_OK;  // as it was: a walk under way keeps its aim
    next.serial = ++place_serial_;
    places_[std::move(key)] = next;
    return KILN_OK;
}

KilnResult Book::settle_job(KilnOwner owner, uint32_t npc_id, uint64_t invocation, uint32_t why) {
    if (!owner || !npc_id) return KILN_ERR_INVALID_ARGUMENT;
    if (why != KILN_ROUTINE_WHY_NONE && why_reason(why) == Reason::None) return KILN_ERR_INVALID_ARGUMENT;
    auto it = assignments_.find(npc_id);
    if (it == assignments_.end()) return KILN_ERR_NOT_FOUND;
    if (it->second.owner != owner) return KILN_ERR_INVALID_ARGUMENT;
    const Runtime& rt = *it->second.runtime;
    if (rt.task != Kind::Job || rt.state != TaskState::Working || rt.invocation != invocation) return KILN_ERR_NOT_FOUND;
    const auto& a = it->second;
    const auto& window = a.plan->windows[static_cast<size_t>(rt.window)];
    const auto p = places_.find(PlaceKey{a.plan->mod, npc_id, window.place});
    if (p == places_.end() || !p->second.set || p->second.serial != rt.aim_serial) return KILN_ERR_NOT_FOUND;
    for (const Settle& q : settles_)
        if (q.npc_id == npc_id && q.invocation == invocation) return KILN_ERR_NOT_FOUND;  // one result per job
    settles_.push_back(Settle{owner, npc_id, invocation, why});
    return KILN_OK;
}

void Book::drop_places(const std::string& mod) {
    for (auto it = places_.begin(); it != places_.end();) {
        if (std::get<0>(it->first) == mod) it = places_.erase(it);
        else ++it;
    }
}

// Since 1.0: the places of a villager's travel windows for this step, from his routine's mod's places; `at` from where the
// server has him (fix), when it could be read.
bool Book::travelling() const {
    for (const auto& [npc, a] : assignments_)
        if (!a.suspended)
            for (const auto& w : a.plan->windows)
                if (travels(w.task)) return true;
    return false;
}

// A station may hand the spot on during the host Pre that submits the result. The old invocation
// keeps its original aim for verification until the next Pre consumes that result. A moved point,
// TargetGone and an explicit withdrawal still invalidate it immediately.
Book::PlaceEntry Book::current_place(uint32_t npc, const Assignment& a, const Window& w) const {
    auto it = places_.find(PlaceKey{a.plan->mod, npc, w.place});
    if (it == places_.end()) return {};
    const auto& p = it->second;
    const auto& rt = *a.runtime;
    if (!p.set && rt.state == TaskState::Working && &w == &a.plan->windows[static_cast<size_t>(rt.window)] &&
        (p.refusal == Reason::StationBusy || p.refusal == Reason::NoIngredients || p.refusal == Reason::NoOutputSpace)) {
        for (const auto& q : settles_)
            if (q.npc_id == npc && q.owner == a.owner && q.invocation == rt.invocation)
                return {true, {rt.aim[0], rt.aim[1], rt.aim[2]}, rt.aim_serial, Reason::None};
    }
    return p;
}

// Since 1.0: why a walk that ended with him at `at` did not reach the place. Within reach of it, only the way is missing.
static Reason short_of(const float at[3], const float place[3], const Window& w) {
    if (at_place(at, place, w.radius_mm, w.height_mm)) return Reason::Unreachable;
    const double dx = static_cast<double>(at[0]) - place[0], dz = static_cast<double>(at[2]) - place[2];
    const double r = w.radius_mm / 1000.0;
    return dx * dx + dz * dz <= r * r ? Reason::OtherFloor : Reason::ShortOfPlace;
}

std::vector<Place> Book::places_for(uint32_t npc_id, const Assignment& a, const Fix* fix) const {
    std::vector<Place> out;
    const auto& windows = a.plan->windows;
    bool any = false;
    for (const Window& w : windows) any = any || travels(w.task);
    if (!any) return out;
    out.resize(windows.size());
    for (size_t i = 0; i < windows.size(); ++i) {
        const Window& w = windows[i];
        if (!travels(w.task)) continue;
        Place& p = out[i];
        const auto point = current_place(npc_id, a, w);
        p.serial = point.serial;
        p.refusal = point.refusal;
        if (!point.set) continue;
        if (!fix || !fix->entity || !fix->session || fix->minute < 0 || fix->teleports < 0) {
            p.refusal = Reason::Unloaded;
            continue;
        }
        if (a.landed && at_place(a.landing, point.pos, w.radius_mm, w.height_mm) &&
            at_place(fix->pos, point.pos, w.radius_mm, w.height_mm)) {
            p.refusal = Reason::Teleported;
            continue;
        }
        p.set = true;
        std::memcpy(p.pos, point.pos, sizeof p.pos);
        p.at = fix && at_place(fix->pos, p.pos, w.radius_mm, w.height_mm);
        p.failed = short_of(fix->pos, p.pos, w);
    }
    return out;
}

// Since 1.0, at Pre, no worker running: the arrival of a travel task, from where the server has the villager now. The
// walk's own word (Runtime::walk) only says when it has stopped; nothing completes by it, by a timeout or by a teleport.
void Book::judge(uint32_t npc_id, Assignment& a, const Fix* fix) {
    Runtime& rt = *a.runtime;
    const bool active = travels(rt.task) && (rt.state == TaskState::Started || rt.state == TaskState::Working);
    const bool seen = a.has_seen;
    const bool readable = a.present && fix && fix->entity && fix->session && fix->minute >= 0 && fix->teleports >= 0;
    const bool replaced = readable && seen && !a.same_worker(*fix);
    const bool teleported = readable && seen && !replaced && rt.teleports != fix->teleports;
    float previous[3];
    std::memcpy(previous, a.seen, sizeof previous);
    // Seed before the first decision, even between tasks. The first step of a walk can itself teleport.
    // A missed read suspends work but must not erase evidence of a jump across that gap.
    if (readable) {
        a.has_seen = true;
        rt.teleports = fix->teleports;
        a.entity = fix->entity;
        a.generation = fix->generation;
        a.session = fix->session;
        std::memcpy(a.seen, fix->pos, sizeof a.seen);
    }
    if (replaced) a.landed = false;
    if (teleported) {
        // A target may temporarily be unavailable (e.g. waiting for stock) when the worker lands.
        a.landed = true;
        std::memcpy(a.landing, fix->pos, sizeof a.landing);
    }
    if (readable && a.landed) {
        const auto current = a.plan->select(fix->minute);
        if (current >= 0 && travels(a.plan->task_at(current))) {
            const auto& w = a.plan->windows[static_cast<size_t>(current)];
            const auto p = places_.find(PlaceKey{a.plan->mod, npc_id, w.place});
            if (p != places_.end() && p->second.set &&
                (!at_place(fix->pos, p->second.pos, w.radius_mm, w.height_mm) ||
                 !at_place(a.landing, p->second.pos, w.radius_mm, w.height_mm))) a.landed = false;
        }
    }
    if (replaced) rt.stop_walk = false;
    if (!active) return;
    if (!readable || !seen || replaced) {
        rt.stop_walk = rt.walking && !replaced;
        rt.walking = false;
        rt.push(TaskState::Suspended, Reason::Unloaded);
        return;
    }
    const Window& w = a.plan->windows[static_cast<size_t>(rt.window)];
    const auto place = current_place(npc_id, a, w);
    if (teleported) {
        // A long jump in the direction of home alone says nothing about the destination.
        const bool home = fix->has_home && distance(fix->home, previous) > distance(fix->home, fix->pos) &&
                          at_place(fix->pos, fix->home, w.radius_mm, w.height_mm);
        rt.stop_walk = rt.walking;
        if (home) {
            rt.push(TaskState::Refused, Reason::HomeReturn);
            rt.skip_window = rt.window;
        } else {
            rt.push(TaskState::Suspended, Reason::Teleported);
        }
        rt.walk = static_cast<uint8_t>(Walk::None);
        rt.walking = false;
        return;
    }
    if (a.plan->select(fix->minute) != rt.window) {
        rt.stop_walk = rt.walking;
        rt.walking = false;
        rt.push(TaskState::Suspended, Reason::Interrupted);
        return;
    }
    if (!place.set) {
        rt.stop_walk = rt.walking;
        rt.walking = false;
        rt.push(TaskState::Suspended, place.refusal);
        return;
    }
    const bool there = at_place(fix->pos, place.pos, w.radius_mm, w.height_mm);
    if (rt.state == TaskState::Working) {
        if (!there || place.serial != rt.aim_serial) rt.push(TaskState::Suspended, Reason::LeftPlace);
        else if (fix->surface && fix->surface(a.owner, fix->pos, place.pos) == Surface::Blocked)
            rt.push(TaskState::Suspended, Reason::Unreachable);
        return;
    }
    // A following target can move every step. A goTo within reach of the current point still needs fresh support.
    if (place.serial != rt.aim_serial && (!there || rt.task != Kind::GoTo)) return;
    const auto walk = static_cast<Walk>(rt.walk);
    if (there && walk != Walk::Dropped && walk != Walk::Failed) {
        const auto support = fix->surface ? fix->surface(a.owner, fix->pos, place.pos) : Surface::Unknown;
        if (support == Surface::Unknown) return;  // budget or unloaded segment
        if (support == Surface::Clear) {
            rt.aim_serial = place.serial;
            std::memcpy(rt.aim, place.pos, sizeof rt.aim);
            rt.push(rt.task == Kind::Job ? TaskState::Working : TaskState::Completed, Reason::None);
            rt.walk = static_cast<uint8_t>(Walk::None);
            rt.stop_walk = rt.walking;
            rt.walking = false;
            return;
        }
        if (rt.walking) return;  // still going around an obstacle
    } else if (walk == Walk::None) return;
    rt.walk = static_cast<uint8_t>(Walk::None);
    rt.push(TaskState::Refused, walk == Walk::Dropped ? Reason::Unreachable : short_of(fix->pos, place.pos, w));
    rt.skip_window = rt.window;
}

void Book::revoke_owner(KilnOwner owner) {
    if (!owner) return;
    std::lock_guard lock(revoke_mu_);
    revoked_.push_back(owner);
}

KilnResult Book::hold(KilnOwner owner, uint32_t npc_id, uint32_t flags) {
    if (!owner || !npc_id || (flags & ~hold_flags_taken())) return KILN_ERR_INVALID_ARGUMENT;
    // since 0.2.0-dev.32.3: a passive hold decides nothing and only keeps the home
    if ((flags & KILN_ROUTINES_HOLD_PASSIVE) && flags != (KILN_ROUTINES_HOLD_PASSIVE | KILN_ROUTINES_HOLD_KEEP_HOME))
        return KILN_ERR_INVALID_ARGUMENT;
    drop_tail(npc_id);  // a new hold takes a tail's place
    auto it = holds_.find(npc_id);
    if (it != holds_.end()) {
        // the one hold: its owner and flags are the latest call's (a fight's hold that becomes a Follow's again)
        it->second.owner = owner;
        it->second.flags = flags;
        return KILN_OK;
    }
    if (holds_.size() >= KILN_ROUTINES_MAX_HOLDS) return KILN_ERR_BUFFER_TOO_SMALL;
    Hold& h = holds_[npc_id];
    h.owner = owner;
    h.flags = flags;
    return KILN_OK;
}

KilnResult Book::release(KilnOwner, uint32_t npc_id) {
    // the hooks read this hold's runtime until the next Pre publishes a list without it: the runtime outlives that list
    // (Pre publishes before anything is freed, and the engine keeps the last two lists)
    auto it = holds_.find(npc_id);
    if (it == holds_.end()) return KILN_ERR_NOT_FOUND;
    if ((it->second.flags & KILN_ROUTINES_HOLD_KEEP_HOME) && tails_.size() < KILN_ROUTINES_MAX_HOLDS) {
        // since 0.2.0-dev.32.3: the tail keeps his home until the game leaves it alone (its way home first)
        Tail& t = tails_[npc_id];
        t.owner = it->second.owner;
        t.runtime = std::move(it->second.runtime);
        t.runtime->tail_done = false;
    } else {
        retired_holds_.push_back(std::move(it->second.runtime));
    }
    holds_.erase(it);
    return KILN_OK;
}

KilnResult Book::worker_rests(uint32_t npc_id) const {
    const auto h = holds_.find(npc_id);
    if (h == holds_.end() || !resting(h->second.flags) || !h->second.rested) return KILN_ERR_NOT_FOUND;
    // a routine that will decide for him from the next Pre on runs inside the worker (one that does already never let it rest)
    for (const Change& c : queue_)
        if (c.npc_id == npc_id && c.op != Op::Remove) return KILN_ERR_NOT_FOUND;
    std::lock_guard lock(revoke_mu_);  // an owner that is going takes its hold with it at the next Pre
    return std::find(revoked_.begin(), revoked_.end(), h->second.owner) == revoked_.end() ? KILN_OK : KILN_ERR_NOT_FOUND;
}

void Book::drop_tail(uint32_t npc_id) {
    auto it = tails_.find(npc_id);
    if (it == tails_.end()) return;
    retired_holds_.push_back(std::move(it->second.runtime));
    tails_.erase(it);
}

void Book::suspend_for_hold(uint32_t npc_id, Assignment& a) {
    if (a.suspended) return;
    const std::string before = snapshot(npc_id, a);
    close_task(npc_id, a, Reason::ManualSuspended, false);
    a.suspended = true;
    a.suspend_reason = "ManualCommand";
    a.runtime->last_reason = Reason::ManualSuspended;
    a.runtime->manual = false;
    a.revision = ++revision_;
    assignment_event(before, snapshot(npc_id, a), "ManualSuspended", false);
}

void Book::complete(const Change& c, bool ok, uint32_t code, std::string reason, uint64_t revision) {
    completions_.push_back(Completion{c.owner, c.done, c.user, c.ticket, ok, code, std::move(reason), c.npc_id, revision});
}

std::string Book::snapshot(uint32_t npc_id, const Assignment& a, const char* state_override) const {
    const Runtime& rt = *a.runtime;
    std::string s = "{\"npcId\":" + std::to_string(npc_id) + ",\"owner\":";
    put_string(s, a.plan->mod);
    s += ",\"key\":";
    put_string(s, a.plan->key);
    s += ",\"planVersion\":" + std::to_string(a.plan->version) + ",\"revision\":" + std::to_string(a.revision) + ",\"assignment\":\"";
    s += state_override ? state_override : a.suspended ? "ManualSuspended" : a.present ? "Assigned" : "PendingSpawn";
    s += "\",\"windowIndex\":" + std::to_string(rt.task == Kind::None ? -1 : rt.window) + ",\"invocation\":" + std::to_string(rt.invocation) +
         ",\"task\":";
    put_optional(s, rt.task == Kind::None ? "" : kind_name(rt.task));
    s += ",\"taskState\":\"";
    s += task_state_name(rt.state);
    s += "\",\"nativeState\":" + std::to_string(a.present ? rt.native_state : 0) + ",\"lastReason\":";
    put_optional(s, a.suspended && rt.last_reason == Reason::ManualSuspended ? std::string_view(a.suspend_reason)
                                                                             : std::string_view(reason_text(rt.last_reason)));
    s += ",\"paused\":";
    s += rt.paused ? "true" : "false";
    s += '}';
    return s;
}

void Book::assignment_event(const std::string& before, const std::string& after, std::string_view reason, bool teardown) {
    std::string s = "{\"type\":\"assignment\",\"before\":";
    s += before.empty() ? "null" : before;
    s += ",\"after\":" + after + ",\"reason\":";
    put_string(s, reason);
    s += ",\"teardown\":";
    s += teardown ? "true" : "false";
    s += '}';
    events_.push_back(std::move(s));
}

void Book::task_event(uint32_t npc_id, const Assignment& a, const TaskEvent& e, bool teardown) {
    std::string s = "{\"type\":\"task\",\"npcId\":" + std::to_string(npc_id) + ",\"key\":";
    put_string(s, a.plan->key);
    s += ",\"planVersion\":" + std::to_string(a.plan->version) + ",\"revision\":" + std::to_string(a.revision) +
         ",\"invocation\":" + std::to_string(e.invocation) + ",\"windowIndex\":" + std::to_string(e.window) + ",\"task\":";
    put_optional(s, e.task == Kind::None ? "" : kind_name(e.task));
    s += ",\"from\":\"";
    s += task_state_name(e.from);
    s += "\",\"to\":\"";
    s += task_state_name(e.to);
    s += "\",\"reason\":";
    put_optional(s, reason_text(e.reason));
    s += ",\"teardown\":";
    s += teardown ? "true" : "false";
    s += '}';
    events_.push_back(std::move(s));
}

void Book::drain(uint32_t npc_id, Assignment& a) {
    Runtime& rt = *a.runtime;
    for (uint32_t i = 0; i < rt.n_events; ++i) task_event(npc_id, a, rt.events[i], false);
    dropped_ += rt.dropped;
    rt.n_events = 0;
    rt.dropped = 0;
}

void Book::close_task(uint32_t npc_id, Assignment& a, Reason why, bool teardown) {
    Runtime& rt = *a.runtime;
    drain(npc_id, a);
    if (rt.state != TaskState::Chosen && rt.state != TaskState::Started && rt.state != TaskState::Working) return;
    rt.push(TaskState::Suspended, why);
    task_event(npc_id, a, rt.events[0], teardown);
    rt.n_events = 0;
}

uint64_t Book::drop(uint32_t npc_id, std::string_view reason) {
    auto it = assignments_.find(npc_id);
    Assignment& a = it->second;
    const std::string before = snapshot(npc_id, a);
    close_task(npc_id, a, Reason::Removed, false);
    a.revision = ++revision_;
    const uint64_t revision = a.revision;
    assignment_event(before, snapshot(npc_id, a, "Removed"), reason, false);
    release_travel(npc_id, a);
    if (a.runtime) retired_holds_.push_back(std::move(a.runtime));
    assignments_.erase(it);
    return revision;
}

// The home protection belongs to Kiln after a walk ends, including replacement and owner teardown.
// Never remove or replace another hold to do this. Keep the old runtime alive with its published binding.
void Book::release_travel(uint32_t npc, Assignment& a) {
    if (!a.has_seen || a.suspended || held(npc) || !(hold_flags_taken() & KILN_ROUTINES_HOLD_KEEP_HOME) ||
        !std::any_of(a.plan->windows.begin(), a.plan->windows.end(), [](const Window& w) { return travels(w.task); })) return;
    auto& tail = tails_[npc];
    if (tail.owner) return;  // another hold already protects the home, leave its runtime alone
    if (!tail.runtime) tail.runtime = std::make_unique<Runtime>();
    tail.entity = a.entity;
    tail.generation = a.generation;
    tail.session = a.session;
    if (a.runtime->walking || a.runtime->stop_walk) {
        tail.runtime->stop_walk = true;
        std::memcpy(tail.runtime->aim, a.runtime->aim, sizeof a.runtime->aim);
    }
}

bool Book::commit(const Resolver& where, const Resolver* saved, const Locator* locate) {
    // 1. owners that went since the last step
    release_revoked();
    std::vector<KilnOwner> gone;
    {
        std::lock_guard lock(revoke_mu_);
        gone.swap(revoked_);
    }
    for (KilnOwner owner : gone) {
        gone_.insert(owner);
        claimed_.erase(owner);
        // its queued changes go without a call: the owner is gone, and nothing of it is called any more
        std::erase_if(queue_, [&](const Change& c) { return c.owner == owner; });
        std::vector<uint32_t> theirs;
        for (auto& [npc, a] : assignments_)
            if (a.owner == owner) theirs.push_back(npc);
        for (uint32_t npc : theirs) drop(npc, "OwnerUnloaded");
        for (auto it = holds_.begin(); it != holds_.end();) {
            if (it->second.owner != owner) {
                ++it;
                continue;
            }
            retired_holds_.push_back(std::move(it->second.runtime));
            it = holds_.erase(it);
        }
        for (auto it = tails_.begin(); it != tails_.end();) {
            if (it->second.owner != owner) {
                ++it;
                continue;
            }
            retired_holds_.push_back(std::move(it->second.runtime));
            it = tails_.erase(it);
        }
    }

    // 2. the queue, in order
    for (Change& c : queue_) {
        auto it = assignments_.find(c.npc_id);
        if (it != assignments_.end() && it->second.owner != c.owner) {
            // another mod's routine is on this villager: nothing is written, no event
            complete(c, false, KILN_ROUTINE_OWNED_BY, "OwnedBy:" + it->second.plan->mod, it->second.revision);
            continue;
        }
        switch (c.op) {
            case Op::Assign: {
                std::string before;
                if (it == assignments_.end()) {
                    it = assignments_.emplace(c.npc_id, Assignment{}).first;
                    it->second.owner = c.owner;
                } else {
                    before = snapshot(c.npc_id, it->second);
                    // the same owner replaces its plan; a manual suspension stays until an explicit resume
                    close_task(c.npc_id, it->second, Reason::Replaced, false);
                    release_travel(c.npc_id, it->second);
                    Runtime& rt = *it->second.runtime;
                    rt.walking = rt.stop_walk = false;
                    rt.window = -1;
                    rt.task = Kind::None;
                    rt.state = TaskState::None;
                    rt.skip_window = Runtime::kNoSkip;
                }
                Assignment& a = it->second;
                a.plan = std::move(c.plan);
                a.revision = ++revision_;
                a.present = where && where(c.npc_id) != 0;
                assignment_event(before, snapshot(c.npc_id, a), before.empty() ? "Assigned" : "Replaced", false);
                complete(c, true, KILN_ROUTINE_OK, "", a.revision);
                break;
            }
            case Op::Restore: {
                // A saved assignment, bound again at its saved revision with its saved suspension. The service forgot
                // the world's assignments when it stopped, so there is normally none; one made since (a mod assigned
                // before world-ready) is the owner's newer word and stays.
                if (it != assignments_.end()) {
                    complete(c, true, KILN_ROUTINE_OK, "", it->second.revision);
                    break;
                }
                it = assignments_.emplace(c.npc_id, Assignment{}).first;
                Assignment& a = it->second;
                a.owner = c.owner;
                a.plan = std::move(c.plan);
                a.revision = c.revision;
                if (c.revision > revision_) revision_ = c.revision;
                a.suspended = c.suspended;
                if (c.suspended) {
                    a.suspend_reason = "ManualCommand";
                    a.runtime->last_reason = Reason::ManualSuspended;
                }
                a.present = where && where(c.npc_id) != 0;
                if (!c.reason.empty()) assignment_event("", snapshot(c.npc_id, a), c.reason, false);
                complete(c, true, KILN_ROUTINE_OK, "", a.revision);
                break;
            }
            case Op::Remove:
                // nothing to remove is already as asked: ok, no revision, no event
                if (it == assignments_.end()) complete(c, true, KILN_ROUTINE_OK, "", 0);
                else complete(c, true, KILN_ROUTINE_OK, "", drop(c.npc_id, "Removed"));
                break;
            case Op::Resume:
                if (it == assignments_.end()) complete(c, false, KILN_ROUTINE_NOT_ASSIGNED, "NotAssigned", 0);
                else if (!it->second.suspended) complete(c, true, KILN_ROUTINE_OK, "", it->second.revision);
                else {
                    Assignment& a = it->second;
                    const std::string before = snapshot(c.npc_id, a);
                    a.suspended = false;
                    a.suspend_reason.clear();
                    a.resumed = true;
                    // the plan decides afresh at the next decision: no task of the plan is running until then
                    Runtime& rt = *a.runtime;
                    rt.task = Kind::None;
                    rt.state = TaskState::None;
                    rt.window = -1;
                    rt.skip_window = Runtime::kNoSkip;
                    rt.manual = false;
                    a.revision = ++revision_;
                    assignment_event(before, snapshot(c.npc_id, a), "Resumed", false);
                    complete(c, true, KILN_ROUTINE_OK, "", a.revision);
                }
                break;
        }
    }
    queue_.clear();
    due_ = settles_.size();

    // 3. Freeze the same hold, release and home-keeping decisions as before. A hold received
    // during the host Pre applies next step, even when another villager has a travel window.
    auto& binds = pending_;
    binds.clear();
    travel_slots_.clear();
    binds.reserve(assignments_.size() + holds_.size() + tails_.size());
    std::map<uint32_t, size_t> slot_of;  // a routine's bind, which a passive hold or a tail shares (since 0.2.0-dev.32.3)
    auto keeps = [&](Bind& b, Runtime* keep, bool tail) {
        b.keep_home = true;
        b.tail = tail;
        b.saved = saved ? (*saved)(b.npc_id) : 0;
        b.keep = keep;
    };
    for (auto& [npc, a] : assignments_) {
        const uintptr_t dynamic = where ? where(npc) : 0;
        a.present = dynamic != 0;
        if (!a.present) a.runtime->native_state = 0;
        if (auto h = holds_.find(npc); h != holds_.end() && !(h->second.flags & KILN_ROUTINES_HOLD_PASSIVE) &&
            // since 1.0: a hold that rests the worker yields to a routine that decides for him, and stands him while one is
            // suspended
            (!resting(h->second.flags) || a.suspended)) {
            suspend_for_hold(npc, a);
            a.was_held = true;
            a.resumed = false;
            continue;
        }
        slot_of[npc] = binds.size();
        binds.push_back(Bind{npc, dynamic, a.plan, !a.suspended, a.runtime.get(), a.resumed});
        if (!a.suspended && std::any_of(a.plan->windows.begin(), a.plan->windows.end(), [](const Window& w) { return travels(w.task); })) {
            // A fresh GoTo on the Resume step wins too. Only a released hold could have
            // left automatic steering in flight. Keep the old cutoff for non-travel plans.
            binds.back().resumed = a.resumed && a.was_held;
            travel_slots_.push_back(binds.size() - 1);
            if (hold_flags_taken() & KILN_ROUTINES_HOLD_KEEP_HOME) keeps(binds.back(), a.runtime.get(), false);
        }
        a.was_held = false;
        a.resumed = false;
    }
    const bool can_rest = (hold_flags_taken() & KILN_ROUTINES_HOLD_REST_WORKER) != 0;  // it can go off while he is held
    for (auto& [npc, h] : holds_) {
        const bool rests = can_rest && resting(h.flags) && !slot_of.count(npc);
        if (!rests) h.runtime->quiet = 0, h.rested = false;  // this step's worker runs, whatever a call in the host's Pre asks
        if (resting(h.flags) && slot_of.count(npc)) {
            // since 1.0: his routine decides, and the worker runs for it; the hold only keeps his home meanwhile
            h.runtime->native_state = 0;
            if (h.flags & KILN_ROUTINES_HOLD_KEEP_HOME) keeps(binds[slot_of[npc]], h.runtime.get(), false);
            continue;
        }
        if (h.flags & KILN_ROUTINES_HOLD_PASSIVE) {
            // since 0.2.0-dev.32.3: decides nothing (the game, or his routine, does); keeps his home
            if (auto s = slot_of.find(npc); s != slot_of.end()) {
                h.runtime->native_state = 0;
                keeps(binds[s->second], h.runtime.get(), false);
                continue;
            }
            Bind b{npc, where ? where(npc) : 0, hold_plan(), false, h.runtime.get()};
            if (!b.dynamic) h.runtime->native_state = 0;
            keeps(b, h.runtime.get(), false);
            binds.push_back(std::move(b));
            continue;
        }
        Bind b{npc, where ? where(npc) : 0, hold_plan(), true, h.runtime.get()};
        if (!b.dynamic) h.runtime->native_state = 0;
        b.hold = true;
        b.skip_worker = (h.flags & KILN_ROUTINES_HOLD_SKIP_WORKER) != 0;
        b.rest_worker = rests;  // since 1.0
        if (rests && !b.dynamic) h.runtime->quiet = 0, h.rested = false;  // he is not in the world: who comes back starts awake
        if (rests && b.dynamic && look_) away_.try_emplace(npc);
        b.get_up = (h.flags & KILN_ROUTINES_HOLD_GET_UP) != 0;    // since 0.2.0-dev.32.3
        b.no_roam = (h.flags & KILN_ROUTINES_HOLD_NO_ROAM) != 0;  // since 0.2.0-dev.32.3
        if (h.flags & KILN_ROUTINES_HOLD_KEEP_HOME) keeps(b, h.runtime.get(), false);
        binds.push_back(std::move(b));
    }
    for (auto& [npc, t] : tails_) {  // since 0.2.0-dev.32.3: the game decides, his home is kept
        if (t.session) {
            Fix current;
            if (!locate || !*locate || !(*locate)(npc, current) || current.entity != t.entity ||
                current.generation != t.generation || current.session != t.session) {
                t.runtime->tail_done = true;
                continue;
            }
        }
        if (auto s = slot_of.find(npc); s != slot_of.end()) {
            keeps(binds[s->second], t.runtime.get(), true);
            continue;
        }
        Bind b{npc, where ? where(npc) : 0, hold_plan(), false, t.runtime.get()};
        keeps(b, t.runtime.get(), true);
        binds.push_back(std::move(b));
    }
    attend(binds, where);
    return !travel_slots_.empty();
}

namespace {

// Since 1.0: a look that could not read the generation is no sign of another body.
bool same_body(uint64_t a, uint64_t b) {
    return static_cast<uint32_t>(a) == static_cast<uint32_t>(b) && (!(a >> 32) || !(b >> 32) || a >> 32 == b >> 32);
}

}  // namespace

// Since 1.0, Pre: who of the villagers in away_ has a worker the game calls in this step, and what was kept for him goes to
// his list entry then. One who is gone, or is another body now, takes nothing with him.
void Book::attend(std::vector<Bind>& binds, const Resolver& where) {
    for (auto it = away_.begin(); it != away_.end();) {
        const uint32_t npc = it->first;
        Away& a = it->second;
        const auto h = holds_.find(npc);
        const bool rests = h != holds_.end() && resting(h->second.flags);
        Stance now;
        // a fight's hold skips his worker for as long as it lasts: he takes no command, then or later
        if ((h != holds_.end() && (h->second.flags & KILN_ROUTINES_HOLD_SKIP_WORKER)) || !look_ || !look_(npc, now)) {
            if (h != holds_.end()) h->second.rested = false;
            it = away_.erase(it);
            continue;
        }
        if (!same_body(a.body, now.body)) {
            if (a.body && h != holds_.end()) h->second.runtime->quiet = 0, h->second.rested = false;
            a = Away{};
        }
        if (!(a.body >> 32)) a.body = now.body;
        a.out = !now.called;
        const bool waiting = a.kept && a.kept->count;
        if (a.out || (!waiting && rests)) {
            ++it;
            continue;
        }
        if (!waiting) {
            it = away_.erase(it);
            continue;
        }
        auto b = std::find_if(binds.begin(), binds.end(), [npc](const Bind& x) { return x.npc_id == npc; });
        if (b == binds.end()) {
            binds.push_back(Bind{npc, where ? where(npc) : 0, hold_plan(), false, &a.kept->runtime});
            b = std::prev(binds.end());
        }
        b->kept = a.kept;
        ++it;
    }
}

// Since 1.0, Post: the commands of a step in which his worker was not called. The game's worker takes a villager's first of a
// step and no other, so that one is kept.
void Book::hear(const std::vector<Command>& sent) {
    std::set<uint32_t> had;
    for (const Command& c : sent) {
        uint32_t npc;
        std::memcpy(&npc, c.data() + commands::kNpcId, sizeof npc);
        const auto it = away_.find(npc);
        if (it == away_.end() || !it->second.out || !had.insert(npc).second) continue;
        if (!it->second.kept) it->second.kept = std::make_shared<Kept>();
        it->second.kept->add(c.data());
        engine_.stats.kept_commands.fetch_add(1, std::memory_order_relaxed);
    }
    for (auto& [npc, a] : away_)
        if (a.kept && a.kept->lost && !std::exchange(a.told, true)) overrun_.push_back(npc);
}

// Since 1.0: he was at rest, and the game does not call his worker (a brain drives him). What would wake it is looked at where
// the game keeps it: his state, which other programs write too, his talk, and the commands (hear). A routine, another hold
// and an owner that goes are the book's own to know (commit, worker_rests).
bool Book::still_rests(uint32_t npc_id, const Away& a) const {
    Stance now;
    return !(a.kept && a.kept->count) && look_ && look_(npc_id, now) && same_body(a.body, now.body) && now.idle && !now.talking;
}

void Book::publish(uint64_t step, const Locator* locate) {
    // A hold or an unreadable, moved or teleported worker wins over an outstanding settlement.
    // A successful effect may already have released its station place. Check against the original aim.
    for (size_t i = 0; i < due_; ++i) {
        const Settle& q = settles_[i];
        auto it = assignments_.find(q.npc_id);
        if (it == assignments_.end() || it->second.owner != q.owner) continue;
        auto& assignment = it->second;
        if (assignment.suspended) continue;
        Runtime& rt = *assignment.runtime;
        if (rt.task != Kind::Job || rt.state != TaskState::Working || rt.invocation != q.invocation) continue;  // it ended meanwhile
        Fix current;
        const auto& w = assignment.plan->windows[static_cast<size_t>(rt.window)];
        if (!assignment.present || !locate || !*locate || !(*locate)(q.npc_id, current)) {
            // This result is consumed once. A later successful read in judge must not strand it in Working.
            rt.push(TaskState::Suspended, Reason::Unloaded);
            continue;
        }
        if (!assignment.same_worker(current) || current.teleports != rt.teleports ||
            current.minute < 0 || assignment.plan->select(current.minute) != rt.window ||
            !at_place(current.pos, rt.aim, w.radius_mm, w.height_mm)) continue;
        const auto p = current_place(q.npc_id, assignment, w);
        if (!p.set || p.serial != rt.aim_serial) continue;
        if (!current.surface || current.surface(assignment.owner, current.pos, rt.aim) != Surface::Clear) {
            rt.push(TaskState::Suspended, Reason::Interrupted);
            continue;
        }
        if (q.why == KILN_ROUTINE_WHY_NONE) rt.push(TaskState::Completed, Reason::None);
        else rt.push(TaskState::Refused, why_reason(q.why));
    }
    settles_.erase(settles_.begin(), settles_.begin() + due_);
    due_ = 0;

    if (pending_.empty()) {
        if (!engine_.empty()) engine_.clear();
        retired_holds_.clear();
        retired_holds_older_.clear();
        return;
    }
    // Assignments change only at commit. The host has now sampled this step's positions and reservations.
    for (size_t i : travel_slots_) {
        auto& b = pending_[i];
        auto& a = assignments_.at(b.npc_id);
        Fix fix;
        const Fix* have = a.present && locate && *locate && (*locate)(b.npc_id, fix) ? &fix : nullptr;
        judge(b.npc_id, a, have);
        b.places = places_for(b.npc_id, a, have);
    }
    engine_.publish(std::move(pending_), step);
    // runtimes of holds released before the list that last named them: the engine keeps the last two lists (the one
    // just retired may still be loaded by a worker of the step before), so they go two Pres after their release
    retired_holds_older_.clear();
    retired_holds_older_.swap(retired_holds_);
}

void Book::post(const std::vector<Command>& sent) {
    // since 1.0: his worker itself knows best whether it was called
    for (auto& [npc, a] : away_)
        if (auto h = holds_.find(npc); h != holds_.end() && std::exchange(h->second.runtime->called, false)) a.out = false;
    hear(sent);
    // a hold's bookkeeping is the hooks' own: never a task event, never a manual suspension
    for (auto& [npc, h] : holds_) {
        h.runtime->n_events = 0;
        h.runtime->dropped = 0;
        h.runtime->manual = false;
        // since 1.0: at rest is of the step just run: his worker was called and rested, or it was not called and nothing
        // woke him since it rested. Who was awake when the calls stopped is not at rest before his worker has said so
        const bool rested = std::exchange(h.runtime->rested, false);
        if (const auto a = away_.find(npc); a == away_.end() || !a->second.out) {
            h.rested = rested;
        } else if (h.rested) {
            h.rested = still_rests(npc, a->second);
            if (h.rested) engine_.stats.away_steps.fetch_add(1, std::memory_order_relaxed);
            else h.runtime->quiet = 0;
        }
    }
    // since 0.2.0-dev.32.3: a tail whose villager had an update with a player near that left his home alone is done
    for (auto it = tails_.begin(); it != tails_.end();) {
        Runtime& rt = *it->second.runtime;
        rt.n_events = 0;
        rt.dropped = 0;
        rt.manual = false;
        if (!rt.tail_done) {
            ++it;
            continue;
        }
        retired_holds_.push_back(std::move(it->second.runtime));
        it = tails_.erase(it);
    }
    for (auto& [npc, a] : assignments_) {
        Runtime& rt = *a.runtime;
        if (a.present) {
            if (auto h = holds_.find(npc); h != holds_.end() && !(h->second.flags & KILN_ROUTINES_HOLD_PASSIVE) &&
                (!resting(h->second.flags) || a.suspended) && h->second.runtime->native_state) {
                rt.native_state = h->second.runtime->native_state;
            }
        }
        const bool manual = rt.manual;
        rt.manual = false;
        if (manual && !a.suspended) {
            // A Reset or GoTo the worker took this step: the assignment first, then the task it ended (the hook already
            // closed it with ManualSuspended).
            std::string before = snapshot(npc, a);
            a.suspended = true;
            a.suspend_reason = "ManualCommand";
            rt.last_reason = Reason::ManualSuspended;
            a.revision = ++revision_;
            assignment_event(before, snapshot(npc, a), "ManualSuspended", false);
        }
        drain(npc, a);
    }
}

void Book::stop() {
    away_.clear();  // since 1.0: what was kept goes with the world, and nothing is read in it any more
    overrun_.clear();
    post();
    for (const Change& c : queue_) {
        auto have = assignments_.find(c.npc_id);
        complete(c, false, KILN_ROUTINE_WORLD_STOPPED, "WorldStopped", have == assignments_.end() ? 0 : have->second.revision);
    }
    queue_.clear();
    engine_.clear();
    for (auto& [npc, a] : assignments_) {
        const std::string before = snapshot(npc, a);
        close_task(npc, a, Reason::WorldStopped, true);
        a.present = false;
        assignment_event(before, snapshot(npc, a, "PendingSpawn"), "WorldStopped", true);
    }
    assignments_.clear();
    places_.clear();  // since 1.0: a world's places are that world's
    settles_.clear();
    pending_.clear();
    travel_slots_.clear();
    due_ = 0;
    holds_.clear();  // the engine was cleared above: no worker reads a hold's runtime any more
    tails_.clear();
    retired_holds_.clear();
    retired_holds_older_.clear();
    revision_ = 0;
    release_revoked();
    std::lock_guard lock(revoke_mu_);
    revoked_.clear();
}

// An owner that was revoked no longer holds its mod, also before the next Pre takes its assignments away: the mod's
// next owner (a reload) can queue its plans at once.
void Book::release_revoked() {
    std::lock_guard lock(revoke_mu_);
    for (KilnOwner owner : revoked_)
        if (auto it = owner_mod_.find(owner); it != owner_mod_.end()) {
            // since 1.0: the mod's places go with it (its next owner sets them again)
            if (auto held = mod_owner_.find(it->second); held != mod_owner_.end() && held->second == owner) {
                drop_places(it->second);
                mod_owner_.erase(held);
            }
            owner_mod_.erase(it);
        }
}

// A managed service tick can precede native Pre. Recheck the authoritative worker at dispatch, not just
// the snapshot of the last decision. A missing read never authorizes an effect.
bool Book::work_current(uint32_t npc, const Assignment& a, const Locator& locate) const {
    const auto& rt = *a.runtime;
    if (!a.present || a.suspended || rt.manual || (held(npc) && !(hold_flags(npc) & KILN_ROUTINES_HOLD_PASSIVE))) return false;
    for (const auto& q : settles_) if (q.npc_id == npc && q.invocation == rt.invocation) return false;
    for (const auto& c : queue_) if (c.npc_id == npc && c.owner == a.owner && (c.op == Op::Remove || c.op == Op::Assign)) return false;
    const auto& w = a.plan->windows[static_cast<size_t>(rt.window)];
    auto p = places_.find(PlaceKey{a.plan->mod, npc, w.place});
    Fix now;
    return p != places_.end() && p->second.set && p->second.serial == rt.aim_serial &&
           locate && locate(npc, now) && a.same_worker(now) && now.teleports == rt.teleports &&
           now.minute >= 0 && a.plan->select(now.minute) == rt.window &&
           at_place(now.pos, rt.aim, w.radius_mm, w.height_mm) && now.surface &&
           now.surface(a.owner, now.pos, rt.aim) == Surface::Clear;
}

bool Book::inspect(uint32_t npc_id, std::string& json, const Locator* current) const {
    auto it = assignments_.find(npc_id);
    if (it == assignments_.end()) return false;
    json = snapshot(npc_id, it->second);
    if (current && it->second.runtime->state == TaskState::Working) {
        json.pop_back();
        json += work_current(npc_id, it->second, *current) ? ",\"workCurrent\":true}" : ",\"workCurrent\":false}";
    }
    return true;
}

std::vector<Completion> Book::take_completions() {
    std::vector<Completion> out;
    out.swap(completions_);
    // an owner revoked since its change completed (between Pre and Post) is not called either
    std::lock_guard lock(revoke_mu_);
    std::erase_if(out, [&](const Completion& c) {
        return gone_.count(c.owner) || std::find(revoked_.begin(), revoked_.end(), c.owner) != revoked_.end();
    });
    return out;
}

std::vector<std::string> Book::take_events() {
    std::vector<std::string> out;
    out.swap(events_);
    return out;
}

}  // namespace kroutines
