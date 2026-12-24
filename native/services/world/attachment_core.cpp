// SPDX-License-Identifier: MIT
#include "attachment_core.h"

#include <algorithm>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <limits>
#include <set>

namespace kw::attachments {
namespace {

constexpr size_t kTestedLinks = 1024;
constexpr size_t kTestedWatches = 256;
constexpr unsigned kAttempts = 8;
constexpr uint32_t kWarnFarOffset = 0;   // kiln-game-value: not a game value: Kiln's own warning key
constexpr uint32_t kWarnManyLinks = 1;   // kiln-game-value: not a game value: Kiln's own warning key
constexpr uint32_t kWarnManyWatches = 2; // kiln-game-value: not a game value: Kiln's own warning key
// The game's return home teleports about a second after it began.
constexpr uint32_t kReturnClocks = 120;

// Whether the rider's safety provider has prepare_exit.
bool takes_exit(const KilnAttachmentSafetyApi& safety) {
    return safety.header.size >= offsetof(KilnAttachmentSafetyApi, prepare_exit) + sizeof(void*) && safety.prepare_exit;
}

State answer(uint32_t reason) {
    State state{};
    state.size = sizeof state;
    state.reason = reason;
    return state;
}

Root encode(const Request& request) {
    const auto& p = request.offset.position;
    const auto& q = request.offset.orientation;
    return {request.parent.entity, {p[0], p[1], p[2]}, {}, {q[0], q[1], q[2], q[3]}};
}

uint32_t problem(const Body& body, bool child) {
    if (body.identity == Identity::Disconnected) return child ? KILN_ATTACH_DISCONNECTED : KILN_ATTACH_PARENT_GONE;
    if (body.identity == Identity::Gone) return child ? KILN_ATTACH_CHILD_GONE : KILN_ATTACH_PARENT_GONE;
    if (body.identity != Identity::Alive) return KILN_ATTACH_CAPABILITY_LOST;
    if (body.dead) return child ? KILN_ATTACH_CHILD_DIED : KILN_ATTACH_PARENT_DIED;
    if (!body.known) return KILN_ATTACH_CAPABILITY_LOST;
    if (!body.has_transform) return KILN_ATTACH_INVALID;
    return KILN_ATTACH_NONE;
}

bool terminal_loss(uint32_t reason) {
    return reason == KILN_ATTACH_CHILD_DIED || reason == KILN_ATTACH_CHILD_GONE ||
           reason == KILN_ATTACH_DISCONNECTED || reason == KILN_ATTACH_WORLD_ENDED;
}

bool target_loss(uint32_t reason) {
    return reason == KILN_ATTACH_PARENT_GONE || reason == KILN_ATTACH_PARENT_DIED;
}

// A voluntary callback cannot veto an already lost rider or mount. Prefer the rider's terminal
// reason if both bodies disappear, so a later life never inherits a forced recovery.
uint32_t exit_loss(Game& game, const Request& request) {
    if (request.child.world != game.world()) return KILN_ATTACH_WORLD_ENDED;
    if (const auto reason = problem(game.inspect(request.child), true); terminal_loss(reason)) return reason;
    const auto parent = problem(game.inspect(request.parent), false);
    return target_loss(parent) ? parent : static_cast<uint32_t>(KILN_ATTACH_NONE);
}

bool animated(const Request& request) {
    return request.target == KILN_ATTACH_TARGET_POINT;
}

bool matches(const Body& body, const Root& root, bool point, uint32_t slot) {
    if (point)
        return body.point == Component::Present && body.slot.target == 0 &&
               body.slot.ignore_orientation == 0 && body.slot.slot == slot && body.slot.root() == root;
    return body.root == Component::Present && body.bytes == root;
}

bool matches(const Body& body, const Root& bytes, const Request& request) {
    return matches(body, bytes, animated(request), request.point);
}

bool exclusive(const Body& body, bool point) {
    return !body.slot_link && body.component(!point) == Component::Absent;
}

bool gone(const Body& body) {
    return body.identity == Identity::Gone || body.identity == Identity::Disconnected;
}

}  // namespace

Lifecycle::Row* Lifecycle::child_row(KilnEntity child) {
    const auto it = rows_.find(child);
    return it == rows_.end() ? nullptr : &it->second;
}

Lifecycle::Row* Lifecycle::row_for(KilnHandle handle) {
    if (!handle) return nullptr;
    const auto it = by_handle_.find(handle);
    if (it == by_handle_.end()) return nullptr;
    Row* row = child_row(it->second);
    return row && (row->current.state.handle == handle || row->pending.state.handle == handle) ? row : nullptr;
}

void Lifecycle::warn_once(KilnOwner owner, uint32_t kind, const char* fmt, ...) {
    const uint64_t key = (owner << 3) | (kind & 7u);
    if (!warned_.insert(key).second) return;
    char buf[384];
    va_list args;
    va_start(args, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, args);
    va_end(args);
    game_.warn(buf);
}

bool Lifecycle::unchanged(KilnEntity child, KilnHandle handle, uint64_t revision) {
    const Row* row = child_row(child);
    return row ? row->current.state.handle == handle && row->revision == revision : handle == 0;
}

uint32_t Lifecycle::check_parent(const Request& request) {
    std::vector<Key> parents{request.parent};
    std::set<KilnEntity> visited;
    while (!parents.empty()) {
        const Key key = parents.back();
        parents.pop_back();
        if (key.entity == request.child.entity) return KILN_ATTACH_CYCLE;
        if (!visited.insert(key.entity).second) continue;
        const Body body = game_.inspect(key);
        if (const auto reason = problem(body, false)) return reason;
        if (body.slot_link || body.root == Component::Unknown || body.point == Component::Unknown)
            return KILN_ATTACH_ENGINE_CONFLICT;
        const Row* row = child_row(key.entity);
        if (!row || !same(row->current.state.relation.child, key)) {
            if (body.root != Component::Absent || body.point != Component::Absent) return KILN_ATTACH_ENGINE_CONFLICT;
            continue;
        }
        const auto& current = row->current.state.relation;
        if (!exclusive(body, animated(current)) ||
            (body.component(animated(current)) == Component::Present && !matches(body, row->current.bytes, current) &&
             (!row->pending.state.handle || !matches(body, row->pending.bytes, row->pending.state.relation))))
            return KILN_ATTACH_ENGINE_CONFLICT;
        parents.push_back(row->current.state.relation.parent);
        if (row->pending.state.handle) parents.push_back(row->pending.state.relation.parent);
    }
    return KILN_ATTACH_NONE;
}

uint32_t Lifecycle::validate(const Request& request, const Row* old, bool* player, AdmittedRider& rider, bool worker) {
    if (request.size < sizeof(Request) || request.reserved || !request.child.entity || !request.parent.entity ||
        !valid_offset(request.offset)) return KILN_ATTACH_INVALID;
    if (!request.child.generation || !request.parent.generation) return KILN_ATTACH_STALE;
    const bool point = animated(request);
    if (point ? request.point >= kSlotCount || request.flags != 0 :
        request.target != KILN_ATTACH_TARGET_ROOT || request.point || request.flags != KILN_ATTACH_INHERIT_SCALE)
        return KILN_ATTACH_INVALID;
    if (request.child.world != request.parent.world || request.child.world != game_.world())
        return KILN_ATTACH_WORLD_MISMATCH;
    if (!game_.available()) return KILN_ATTACH_CAPABILITY_LOST;
    const Body child = game_.inspect(request.child);
    if (const auto reason = problem(child, true)) return reason;
    // A same-kind replacement is a single checked write. Changing component
    // kinds requires an explicit End before attaching the other kind.
    if (!exclusive(child, point) || (old ? !matches(child, old->current.bytes, old->current.state.relation) :
                                             child.component(point) != Component::Absent))
        return KILN_ATTACH_ENGINE_CONFLICT;
    *player = child.player;
    if (child.player && !game_.rider_ready(request.child, rider, worker)) return KILN_ATTACH_GUARD_UNAVAILABLE;
    if (point) {
        if (child.moving_platform || !game_.point_ready(request.parent, request.point))
            return KILN_ATTACH_POINT_UNAVAILABLE;
    }
    return check_parent(request);
}

// How high a seat lies above the mount's origin (rider_pairs.h), infinite when that is not known. Only a root seat's
// height is in its offset; the seat inherits the mount's scale.
float Lifecycle::seat_height(const Request& seat) {
    constexpr float unknown = std::numeric_limits<float>::infinity();
    float scale = 0;
    if (animated(seat) || !game_.body_scale(seat.parent, &scale) || !std::isfinite(scale) || scale <= 0) return unknown;
    return scale * seat.offset.position[1];
}

State Lifecycle::attach(KilnOwner owner, Request request) {
    if (!game_.owner_alive(owner)) return answer(KILN_ATTACH_NOT_OWNER);
    const Row* old = child_row(request.child.entity);
    if (old && !same(old->current.state.relation.child, request.child)) return answer(KILN_ATTACH_STALE);
    if (old && old->current.state.owner != owner) return answer(KILN_ATTACH_NOT_OWNER);
    if (old && (old->current.state.state != KILN_ATTACH_ACTIVE || old->pending.state.handle))
        return answer(KILN_ATTACH_BUSY);
    bool player = false;
    AdmittedRider rider{};
    if (const auto reason = validate(request, old, &player, rider)) return answer(reason);
    if (player && (old || !game_.safety())) return answer(KILN_ATTACH_GUARD_UNAVAILABLE);

    const KilnHandle old_id = old ? old->current.state.handle : 0;
    const uint64_t old_revision = old ? old->revision : 0;
    const KilnHandle handle = next_++;
    State proposal{sizeof(State), KILN_ATTACH_PENDING, KILN_ATTACH_NONE, 0, handle, owner, request};
    if (old) {
        State previous = old->current.state;
        previous.reason = KILN_ATTACH_REPLACED;
        if (!notify(KILN_ATTACH_BEFORE_END, previous)) return answer(KILN_ATTACH_VETOED);
        if (!unchanged(request.child.entity, old_id, old_revision)) return answer(KILN_ATTACH_STALE);
    }
    if (!notify(KILN_ATTACH_BEFORE_ATTACH, proposal)) return answer(KILN_ATTACH_VETOED);
    if (!game_.owner_alive(owner)) return answer(KILN_ATTACH_NOT_OWNER);
    if (!unchanged(request.child.entity, old_id, old_revision)) return answer(KILN_ATTACH_STALE);
    old = child_row(request.child.entity);
    if (const auto reason = validate(request, old, &player, rider)) return answer(reason);

    Link link{proposal, encode(request)};
    link.rider = rider;
    if (player) {
        if (old || !(link.safety = game_.safety()) ||
            link.safety->begin(owner, handle, &request, &link.guard) != KILN_OK || !link.guard)
            return answer(KILN_ATTACH_GUARD_UNAVAILABLE);
    }
    size_t count = 0;
    {
        std::lock_guard lock(graph_mutex_);
        Row& row = rows_[request.child.entity];
        if (old) row.pending = link;
        else row.current = link;
        by_handle_[handle] = request.child.entity;
        row.tries = 0;
        ++row.revision;
        count = rows_.size();
    }
    if (!old && count > kTestedLinks)
        warn_once(owner, kWarnManyLinks,
                  "attachments: %zu active links exceeds the tested %zu; large attachment graphs increase per-step inspection cost",
                  count, kTestedLinks);
    if (far_offset(request.offset))
        warn_once(owner, kWarnFarOffset,
                  "attachments: offset (%.6g, %.6g, %.6g) m exceeds the tested +-1,000,000 m range; far offsets may lose float32 precision or place the child outside loaded areas",
                  request.offset.position[0], request.offset.position[1], request.offset.position[2]);
    return proposal;
}

State Lifecycle::update(KilnOwner owner, KilnHandle handle, const Offset& offset) {
    Row* row = row_for(handle);
    if (!row || row->current.state.handle != handle) return answer(KILN_ATTACH_STALE);
    if (row->current.state.owner != owner || !game_.owner_alive(owner)) return answer(KILN_ATTACH_NOT_OWNER);
    if (row->current.state.state != KILN_ATTACH_ACTIVE || row->pending.state.handle) return answer(KILN_ATTACH_BUSY);
    Link next = row->current;
    next.state.relation.offset = offset;
    bool player = false;
    if (const auto reason = validate(next.state.relation, row, &player, next.rider)) {
        if (terminal_loss(reason) || (next.guard && target_loss(reason))) retire(*row, reason);
        else if (next.guard && reason == KILN_ATTACH_WORLD_MISMATCH) retire(*row, KILN_ATTACH_WORLD_ENDED);
        else if (next.guard && (reason == KILN_ATTACH_GUARD_UNAVAILABLE || reason == KILN_ATTACH_POINT_UNAVAILABLE))
            retire(*row, KILN_ATTACH_CAPABILITY_LOST);
        return answer(reason);
    }
    if (player && (!next.guard || !next.safety->update(next.guard, &next.state.relation)))
        return answer(KILN_ATTACH_GUARD_UNAVAILABLE);
    next.state.state = KILN_ATTACH_PENDING;
    next.bytes = encode(next.state.relation);
    {
        std::lock_guard lock(graph_mutex_);
        row->pending = next;
        row->tries = 0;
        ++row->revision;
    }
    if (far_offset(offset))
        warn_once(owner, kWarnFarOffset,
                  "attachments: offset (%.6g, %.6g, %.6g) m exceeds the tested +-1,000,000 m range; far offsets may lose float32 precision or place the child outside loaded areas",
                  offset.position[0], offset.position[1], offset.position[2]);
    return next.state;
}

bool Lifecycle::observed_point(KilnEntity child_entity, KilnAttachmentPointObservation& out) {
    const Row* row = child_row(child_entity);
    if (!row) return false;
    const auto& link = row->current;
    auto rider = link.rider;
    const auto& state = link.state;
    const auto& request = state.relation;
    if (state.state != KILN_ATTACH_ACTIVE || !link.confirmed || !animated(request) ||
        request.child.world != game_.world() || !game_.available() || !game_.owner_alive(state.owner)) return false;
    const Body child = game_.inspect(request.child);
    if (problem(child, true) || child.moving_platform || !exclusive(child, true) ||
        child.player != (link.guard != 0) ||
        (child.player && (!game_.rider_ready(request.child, rider) || !link.safety->valid(link.guard))) ||
        !matches(child, link.bytes, request) || problem(game_.inspect(request.parent), false) ||
        !game_.point_ready(request.parent, request.point)) return false;
    out = {sizeof(out), request.point, request.parent, request.child, request.offset, 0, state.handle, link.confirmed};
    return true;
}

State Lifecycle::query(KilnOwner owner, KilnHandle handle) {
    if (const Row* row = row_for(handle)) {
        const State& state = row->current.state.handle == handle ? row->current.state : row->pending.state;
        return state.owner == owner ? state : answer(KILN_ATTACH_NOT_OWNER);
    }
    const auto it = terminal_.find(handle);
    if (it == terminal_.end()) return answer(KILN_ATTACH_STALE);
    return it->second.owner == owner ? it->second : answer(KILN_ATTACH_NOT_OWNER);
}

State Lifecycle::end(KilnOwner owner, KilnHandle handle) { return end_as(owner, handle, KILN_ATTACH_EXIT_NORMAL); }

State Lifecycle::end_as(KilnOwner owner, KilnHandle handle, uint32_t exit) {
    if (exit > KILN_ATTACH_EXIT_LET_GO) return answer(KILN_ATTACH_INVALID);
    Row* row = row_for(handle);
    if (!row) return answer(KILN_ATTACH_STALE);
    const Link link = row->current;
    if (link.state.owner != owner || !game_.owner_alive(owner)) return answer(KILN_ATTACH_NOT_OWNER);
    if (link.state.handle != handle)
        return row->pending.state.state == KILN_ATTACH_ENDING ? row->pending.state : answer(KILN_ATTACH_BUSY);
    if (link.guard) {
        if (const auto reason = exit_loss(game_, link.state.relation)) {
            retire(*row, reason);
            return row->current.state;
        }
    }
    if (link.state.state == KILN_ATTACH_ENDING) return link.state;
    if (row->pending.state.handle) return answer(KILN_ATTACH_BUSY);
    // A rider's chosen exit goes to its safety provider as chosen; a provider that cannot take it ends nothing.
    const bool chosen = link.guard && exit != KILN_ATTACH_EXIT_NORMAL;
    if (chosen && !takes_exit(*link.safety))
        return answer(KILN_ATTACH_GUARD_UNAVAILABLE);
    const uint64_t revision = row->revision;
    State proposal = link.state;
    proposal.reason = KILN_ATTACH_VOLUNTARY;
    const bool allowed = notify(KILN_ATTACH_BEFORE_END, proposal);
    if (!allowed && !link.guard) return answer(KILN_ATTACH_VETOED);
    if (!game_.owner_alive(owner)) return answer(KILN_ATTACH_NOT_OWNER);
    if (!unchanged(link.state.relation.child.entity, handle, revision)) return answer(KILN_ATTACH_STALE);
    const auto& relation = link.state.relation;
    if (relation.child.world != game_.world()) {
        retire(*row, KILN_ATTACH_WORLD_ENDED);
        return answer(KILN_ATTACH_STALE);
    }
    if (const auto reason = problem(game_.inspect(relation.child), true)) {
        if (terminal_loss(reason)) retire(*row, reason);
        return answer(reason);
    }
    if (const auto reason = problem(game_.inspect(relation.parent), false)) {
        if (link.guard && target_loss(reason)) retire(*row, reason);
        return answer(reason);
    }
    auto rider = link.rider;
    if (link.guard && !game_.rider_ready(relation.child, rider)) {
        retire(*row, KILN_ATTACH_CAPABILITY_LOST);
        return row->current.state;
    }
    if (!allowed) return answer(KILN_ATTACH_VETOED);
    if (link.guard && (chosen ? link.safety->prepare_exit(link.guard, exit)
                              : link.safety->prepare_end(link.guard, KILN_ATTACH_VOLUNTARY)) != KILN_OK)
        return answer(KILN_ATTACH_GUARD_UNAVAILABLE);
    retire(*row, KILN_ATTACH_VOLUNTARY);
    return row->current.state;
}

State Lifecycle::force_end(KilnOwner owner, KilnHandle handle) {
    Row* row = row_for(handle);
    if (!row) return query(owner, handle);
    if (row->current.state.owner != owner || !game_.owner_alive(owner)) return answer(KILN_ATTACH_NOT_OWNER);
    if (row->current.state.handle != handle) {
        // A replacement owns a separate receipt. Invalidate its scheduled write immediately.
        // Advance reconciles the worker result before deciding which relation is installed.
        std::lock_guard lock(graph_mutex_);
        auto& state = row->pending.state;
        if (state.state != KILN_ATTACH_ENDING) {
            state.state = KILN_ATTACH_ENDING;
            state.reason = KILN_ATTACH_FORCED;
            ++row->revision;
        }
        return state;
    }
    const auto loss = exit_loss(game_, row->current.state.relation);
    retire(*row, loss ? loss : static_cast<uint32_t>(KILN_ATTACH_FORCED));
    return row->current.state;
}

void Lifecycle::retire(Row& row, uint32_t reason) {
    if (row.current.state.state == KILN_ATTACH_ENDING) {
        const auto previous = row.current.state.reason;
        const bool upgrade = previous == KILN_ATTACH_VOLUNTARY &&
            (reason == KILN_ATTACH_FORCED || reason == KILN_ATTACH_OWNER_UNLOADED || target_loss(reason));
        if (terminal_loss(previous) || (!terminal_loss(reason) && !upgrade)) return;
    }
    if (row.current.guard && reason != KILN_ATTACH_VOLUNTARY)
        row.deferred_prepare = row.current.safety->prepare_end(row.current.guard, reason) == KILN_ERR_WRONG_THREAD;
    std::lock_guard lock(graph_mutex_);
    row.current.state.state = KILN_ATTACH_ENDING;
    row.current.state.reason = reason;
    ++row.revision;
}

void Lifecycle::terminal(Link& link, uint32_t reason, std::vector<State>& events) {
    if (link.guard) link.safety->complete_end(link.guard, reason);
    State state = link.state;
    state.state = KILN_ATTACH_ENDED;
    state.reason = reason;
    terminal_[state.handle] = state;
    terminal_order_.push_back(state.handle);
    if (terminal_order_.size() > kTestedLinks) {
        terminal_.erase(terminal_order_.front());
        terminal_order_.pop_front();
    }
    events.push_back(state);
}

// Whether the component on the child is the one this row wrote.
bool Lifecycle::ours(const Row& row, const Body& child) {
    const Link& current = row.current;
    const Link& pending = row.pending;
    return ((row.installed || row.submitted) && matches(child, current.bytes, current.state.relation)) ||
           (row.submitted && pending.state.handle && matches(child, pending.bytes, pending.state.relation));
}

std::vector<Leaving> Lifecycle::leaving(uint32_t clock) {
    std::vector<Leaving> out;
    for (auto& [_, row] : rows_) {
        const Request& seat = row.current.state.relation;
        // Also a relation that is ending: its component is still there in this step.
        if (!row.current.guard || row.left || seat.child.world != game_.world()) continue;
        const auto call = game_.call(seat.child);
        // The return home teleports some steps after it began, and its teleport can wait for some more.
        row.returning = call.returning || (row.returning && clock - row.returned_at <= kReturnClocks);
        if (call.returning || (row.returning && call.teleport)) row.returned_at = clock;
        if (call.teleport && (call.kiln || !row.returning) && ours(row, game_.inspect(seat.child)))
            out.push_back({seat.child, seat.parent.entity, animated(seat)});
    }
    return out;
}

void Lifecycle::left(KilnEntity child) {
    Row* row = child_row(child);
    if (!row || !row->current.guard) return;
    {
        std::lock_guard lock(graph_mutex_);
        row->left = true;
        row->current.bytes.parent = row->pending.bytes.parent = kNobody;
    }
    const Link& link = row->current;
    if (link.state.state == KILN_ATTACH_ENDING) return;
    const bool off = (takes_exit(*link.safety)
                          ? link.safety->prepare_exit(link.guard, KILN_ATTACH_EXIT_TELEPORTED)
                          : link.safety->prepare_end(link.guard, KILN_ATTACH_VOLUNTARY)) == KILN_OK;
    retire(*row, off ? KILN_ATTACH_VOLUNTARY : KILN_ATTACH_CAPABILITY_LOST);
}

std::vector<Work> Lifecycle::advance(const std::vector<Result>& results) {
    seated_.clear();
    if (idle()) return {};
    std::map<KilnHandle, Result> applied;
    for (const Result& result : results) applied.emplace(result.handle, result);
    std::vector<Work> work;
    std::vector<std::pair<uint32_t, State>> notices;
    const uint64_t world = game_.world();
    const bool available = game_.available();

    for (auto it = rows_.begin(); it != rows_.end();) {
        Row& row = it->second;
        Link& current = row.current;
        Link& pending = row.pending;
        const bool point = animated(current.state.relation);
        const auto result = applied.find(pending.state.handle ? pending.state.handle : current.state.handle);
        if (result != applied.end() && result->second.submitted) row.submitted = true;

        const Key child_key = current.state.relation.child;
        const Body child = game_.inspect(child_key);
        std::vector<State> ended;
        const auto finish_pending = [&](uint32_t reason) {
            if (pending.state.handle && pending.state.handle != current.state.handle) {
                by_handle_.erase(pending.state.handle);
                terminal(pending, reason, ended);
            }
            pending = {};
        };
        const auto emit_ended = [&] {
            for (const auto& state : ended) notices.emplace_back(KILN_ATTACH_FINAL_END, state);
            ended.clear();
        };

        // Confirm the command first, also when the owner has retired since it was issued. Teardown keeps precedence:
        // a change the engine accepted earlier but shows only after an end began is removed below, never published.
        uint32_t confirmed_phase = 0;
        const bool cancelled = pending.state.state == KILN_ATTACH_ENDING;
        if (row.submitted && pending.state.handle && current.state.state != KILN_ATTACH_ENDING &&
            matches(child, pending.bytes, pending.state.relation)) {
            const bool changed_handle = pending.state.handle != current.state.handle;
            if (changed_handle) {
                by_handle_.erase(current.state.handle);
                terminal(current, KILN_ATTACH_REPLACED, ended);
            }
            current = pending;
            current.state.state = KILN_ATTACH_ACTIVE;
            ++current.confirmed;
            pending = {};
            row.submitted = false;
            row.tries = 0;
            ++row.revision;
            emit_ended();
            if (cancelled) retire(row, KILN_ATTACH_FORCED);
            else confirmed_phase = changed_handle ? KILN_ATTACH_ATTACHED : KILN_ATTACH_UPDATED;
        } else if (cancelled && current.state.state != KILN_ATTACH_ENDING &&
                   (!row.submitted || matches(child, current.bytes, current.state.relation))) {
            // The replacement did not take effect. Keep the confirmed link and its receipt.
            finish_pending(KILN_ATTACH_FORCED);
            row.submitted = false;
            row.tries = 0;
            ++row.revision;
            emit_ended();
        }
        if (row.submitted && current.state.state == KILN_ATTACH_PENDING && matches(child, current.bytes, current.state.relation)) {
            current.state.state = KILN_ATTACH_ACTIVE;
            ++current.confirmed;
            row.installed = true;
            row.submitted = false;
            row.tries = 0;
            ++row.revision;
            confirmed_phase = KILN_ATTACH_ATTACHED;
        }

        uint32_t reason = KILN_ATTACH_NONE;
        if (child_key.world != world) reason = KILN_ATTACH_WORLD_ENDED;
        else {
            reason = problem(child, true);
            if (!terminal_loss(reason) && !game_.owner_alive(current.state.owner)) reason = KILN_ATTACH_OWNER_UNLOADED;
        }
        // Record target loss before the expected withdrawal of the worker permit can hide it.
        // The receipt changes, but recovery still honors the rider's earlier choice to get off in place.
        if (current.guard && current.state.state == KILN_ATTACH_ENDING &&
            current.state.reason == KILN_ATTACH_VOLUNTARY && !terminal_loss(reason)) {
            const auto parent = problem(game_.inspect(current.state.relation.parent), false);
            if (target_loss(parent)) reason = parent;
        }
        if (!reason && child.component(point) == Component::Unknown) reason = KILN_ATTACH_CAPABILITY_LOST;
        if (!reason && !available) reason = KILN_ATTACH_CAPABILITY_LOST;
        if (!reason && child.player && !current.guard) reason = KILN_ATTACH_GUARD_UNAVAILABLE;
        if (!reason && current.guard && !current.safety->valid(current.guard)) reason = KILN_ATTACH_CAPABILITY_LOST;
        if (!reason && current.guard && (!child.player || !game_.rider_ready(child_key, current.rider)))
            reason = KILN_ATTACH_CAPABILITY_LOST;

        if (!reason && current.state.state != KILN_ATTACH_ENDING) {
            const Body parent = game_.inspect(current.state.relation.parent);
            reason = problem(parent, false);
            if (!reason && point && (child.moving_platform ||
                !game_.point_ready(current.state.relation.parent, current.state.relation.point)))
                reason = KILN_ATTACH_CAPABILITY_LOST;
            if (!reason && current.state.state == KILN_ATTACH_ACTIVE &&
                (!exclusive(child, point) || !matches(child, current.bytes, current.state.relation)))
                reason = KILN_ATTACH_ENGINE_CONFLICT;
            if (!reason && (current.state.state == KILN_ATTACH_PENDING || pending.state.handle) && row.tries >= kAttempts) {
                if (current.state.state == KILN_ATTACH_PENDING) reason = KILN_ATTACH_ENGINE_CONFLICT;
                else if (child.component(point) != Component::Unknown) {
                    finish_pending(KILN_ATTACH_ENGINE_CONFLICT);
                    row.submitted = false;
                    ++row.revision;
                }
            }
        }
        if (reason) retire(row, reason);
        else if (confirmed_phase) notices.emplace_back(confirmed_phase, current.state);

        if (current.state.state == KILN_ATTACH_ENDING) {
            // A tick-thread system callback can revoke the relation mid-step.
            // Recovery can only take over at the drained edge, before removal.
            if (row.deferred_prepare) {
                current.safety->prepare_end(current.guard, current.state.reason);
                row.deferred_prepare = false;
            }
            const bool same_world = child_key.world == world;
            const bool own = ours(row, child);
            if (!same_world || gone(child) || (child.identity == Identity::Alive &&
                child.component(point) != Component::Unknown && !own) ||
                (!row.submitted && !row.installed)) {
                finish_pending(current.state.reason);
                by_handle_.erase(current.state.handle);
                terminal(current, current.state.reason, ended);
                emit_ended();
                it = rows_.erase(it);
                continue;
            }
            if (own && child.identity == Identity::Alive)
                work.push_back({Operation::Remove, current.state.handle, child_key, {},
                                point ? child.slot.root() : child.bytes, {}, false, row.revision, point, child.slot.slot});
        } else if (current.state.state == KILN_ATTACH_PENDING && child.component(point) != Component::Unknown) {
            bool player = false;
            const auto refused = validate(current.state.relation, nullptr, &player, current.rider);
            if (refused || (player && !current.guard)) {
                retire(row, refused ? refused : static_cast<uint32_t>(KILN_ATTACH_GUARD_UNAVAILABLE));
            } else if (!player || !game_.call(child_key).teleport) {  // a seat put on in the step of a teleport would undo it
                work.push_back({Operation::Add, current.state.handle, child_key, current.state.relation.parent, {}, current.bytes,
                                current.guard != 0, row.revision, point, 0, static_cast<uint8_t>(current.state.relation.point)});
                ++row.tries;
            }
        } else if (pending.state.handle && child.component(point) != Component::Unknown) {
            bool player = false;
            const auto refused = validate(pending.state.relation, &row, &player, pending.rider);
            if (refused || (player && !current.guard)) {
                finish_pending(refused ? refused : static_cast<uint32_t>(KILN_ATTACH_GUARD_UNAVAILABLE));
                row.submitted = false;
                ++row.revision;
            } else {
                work.push_back({Operation::Write, pending.state.handle, child_key, pending.state.relation.parent,
                                current.bytes, pending.bytes, current.guard != 0, row.revision, point,
                                static_cast<uint8_t>(current.state.relation.point), static_cast<uint8_t>(pending.state.relation.point)});
                ++row.tries;
            }
        }
        // A player sits where their seat is in the engine as this step starts, however the relation is about to end.
        if (current.guard && !row.left && child.identity == Identity::Alive) {
            const Request* seat = nullptr;
            if (matches(child, current.bytes, current.state.relation)) seat = &current.state.relation;
            else if (row.submitted && pending.state.handle && matches(child, pending.bytes, pending.state.relation))
                seat = &pending.state.relation;
            if (seat) seated_.push_back({child_key.entity, seat->parent.entity, seat_height(*seat)});
        }
        emit_ended();
        ++it;
    }
    for (const auto& [phase, state] : notices) notify(phase, state);
    return work;
}

void Lifecycle::world_stopping() {
    seated_.clear();
    warned_.clear();
    if (idle()) return;
    std::vector<State> ended;
    for (auto& [_, row] : rows_) {
        retire(row, KILN_ATTACH_WORLD_ENDED);
        if (row.pending.state.handle && row.pending.state.handle != row.current.state.handle)
            terminal(row.pending, KILN_ATTACH_WORLD_ENDED, ended);
        terminal(row.current, KILN_ATTACH_WORLD_ENDED, ended);
    }
    rows_.clear();
    by_handle_.clear();
    for (const State& state : ended) notify(KILN_ATTACH_FINAL_END, state);
}

// The verified program runs after Pre and before Post. Tick API calls are excluded from the program itself.
bool Lifecycle::can_execute(const Work& work) {
    std::lock_guard lock(graph_mutex_);
    const Row* row = child_row(work.child.entity);
    if (!row || row->revision != work.revision || !same(row->current.state.relation.child, work.child) ||
        work.child.world != game_.world()) return false;
    if (work.operation == Operation::Remove) {
        if (row->current.state.state != KILN_ATTACH_ENDING || row->current.state.handle != work.handle) return false;
        const Body child = game_.inspect(work.child);
        return child.identity == Identity::Alive && matches(child, work.before, work.point, work.before_slot);
    }
    if (!game_.owner_alive(row->current.state.owner)) return false;
    const bool replacing = work.operation == Operation::Write;
    bool player = false;
    const Link& link = replacing ? row->pending : row->current;
    auto rider = link.rider;
    if (link.state.handle != work.handle || validate(link.state.relation, replacing ? row : nullptr, &player, rider, true) ||
        player != work.player) return false;
    return !player || (link.safety && link.guard && link.safety->valid(link.guard));
}

KilnHandle Lifecycle::watch(KilnOwner owner, KilnAttachmentWatchFn callback, void* user) {
    if (!game_.owner_alive(owner) || !callback) return 0;
    std::erase_if(watches_, [&](const auto& entry) { return !game_.owner_alive(entry.second.owner); });
    const auto id = next_++;
    watches_.emplace(id, Watch{owner, callback, user});
    if (watches_.size() > kTestedWatches)
        warn_once(owner, kWarnManyWatches,
                  "attachments: %zu watches exceeds the tested %zu; every attachment event invokes all registered watches",
                  watches_.size(), kTestedWatches);
    return id;
}

bool Lifecycle::unwatch(KilnOwner owner, KilnHandle handle) {
    const auto it = watches_.find(handle);
    if (it == watches_.end() || it->second.owner != owner) return false;
    watches_.erase(it);
    return true;
}

bool Lifecycle::notify(uint32_t phase, const State& state) {
    const bool vetoable = phase == KILN_ATTACH_BEFORE_END || phase == KILN_ATTACH_BEFORE_ATTACH;
    if (notifying_ >= 8) return !vetoable;
    ++notifying_;
    std::vector<KilnHandle> snapshot;
    for (const auto& [id, _] : watches_) snapshot.push_back(id);
    bool accepted = true;
    for (KilnHandle id : snapshot) {
        const auto it = watches_.find(id);
        if (it == watches_.end()) continue;
        const auto watch = it->second;
        if (!game_.owner_alive(watch.owner)) {
            watches_.erase(it);
            continue;
        }
        if (!game_.invoke(watch.callback, phase, state, watch.user) && vetoable) {
            accepted = false;
            break;
        }
    }
    --notifying_;
    return accepted;
}

}  // namespace kw::attachments
