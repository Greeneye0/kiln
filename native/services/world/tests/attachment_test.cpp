// SPDX-License-Identifier: MIT
#include "../attachment_core.h"
#include "../attachment_rider.h"

#include <algorithm>
#include <cmath>
#include <cstdlib>
#include <iostream>
#include <limits>
#include <thread>
#include <utility>

namespace {
using namespace kw::attachments;
unsigned checks = 0;

void check(bool value, const char* message) {
    ++checks;
    if (!value) {
        std::cerr << message << '\n';
        std::exit(1);
    }
}

struct FakeGame final : Game {
    uint64_t session = 10;
    bool on = true, owner = true;
    bool allow_exit = true, guard_valid = true, inside_system = false;
    unsigned exits = 0;  // chosen exits the guard took (prepare_exit)
    uint32_t last_exit = 0;
    bool use_trimmed = false;
    KilnAttachmentSafetyApi trimmed{};  // an older provider's shorter table
    Key qualified_rider{};
    bool any_rider = false;  // several riders at once
    uint32_t bot_id = 1;
    bool rider_ready(Key key, AdmittedRider& binding, bool worker) override {
        if ((!any_rider && !same(qualified_rider, key)) || (worker && !binding.id)) return false;
        if (!binding.id) binding.id = bot_id;
        return binding.id == bot_id;
    }
    std::map<KilnEntity, Call> calls;  // the teleports that wait
    Call call(Key key) override {
        const auto it = calls.find(key.entity);
        return it == calls.end() ? Call{} : it->second;
    }
    std::map<KilnEntity, uint64_t> slots;
    std::map<KilnEntity, float> scales;  // a body without one cannot be read
    bool body_scale(Key key, float* scale) override {
        const auto it = scales.find(key.entity);
        if (it == scales.end()) return false;
        *scale = it->second;
        return true;
    }
    unsigned begun = 0, preparing = 0, completed = 0;
    uint32_t final_reason = 0;
    inline static FakeGame* current = nullptr;
    std::map<KilnEntity, std::pair<Key, Body>> entities;

    std::vector<std::string> warnings;
    void warn(const char* msg) override { warnings.emplace_back(msg); }

    uint64_t world() override { return session; }
    bool available() override { return on; }
    bool point_ready(Key key, uint32_t point) override {
        return key.world == session && (slots[key.entity] & (uint64_t{1} << point));
    }
    bool owner_alive(KilnOwner mod) override { return owner || mod == 20; }
    const KilnAttachmentSafetyApi* safety() override {
        return current != this ? nullptr : use_trimmed ? &trimmed : &guard;
    }

    Body inspect(Key key) override {
        const auto it = entities.find(key.entity);
        if (it == entities.end() || it->second.first.generation != key.generation || session != key.world) {
            Body b;
            b.identity = Identity::Gone;
            return b;
        }
        if (!same(it->second.first, key)) {
            Body b;
            b.identity = Identity::Disconnected;
            return b;
        }
        return it->second.second;
    }

    Key spawn(KilnEntity id, bool player = false) {
        const Key key{id, 1, session, player ? 123u : 0u};
        if (player && !qualified_rider.entity) qualified_rider = key;
        entities[id] = {key, Body{Identity::Alive, true, player, false, true, false, Component::Absent, {}}};
        return key;
    }

    const KilnAttachmentSafetyApi guard = {
        {sizeof(KilnAttachmentSafetyApi), 1},
        [](KilnOwner, KilnHandle, const Request*, KilnHandle* out) -> KilnResult {
            *out = ++current->begun;
            return KILN_OK;
        },
        [](KilnHandle) { return current->guard_valid; },
        [](KilnHandle, const Request*) { return current->guard_valid; },
        [](KilnHandle, uint32_t reason) -> KilnResult {
            if (current->inside_system) return KILN_ERR_WRONG_THREAD;
            ++current->preparing;
            current->final_reason = reason;
            return current->allow_exit ? KILN_OK : KILN_ERR_UNAVAILABLE;
        },
        [](KilnHandle, uint32_t reason) {
            check(current->preparing > 0, "recovery preparation precedes completion");
            ++current->completed;
            current->final_reason = reason;
        },
        [](KilnHandle, uint32_t exit) -> KilnResult {
            if (!current->allow_exit) return KILN_ERR_UNAVAILABLE;
            ++current->preparing;
            ++current->exits;
            current->last_exit = exit;
            current->final_reason = KILN_ATTACH_VOLUNTARY;
            return KILN_OK;
        },
    };
};

Request root(Key parent, Key child, float position = 1) {
    return {sizeof(Request), KILN_ATTACH_TARGET_ROOT, KILN_ATTACH_INHERIT_SCALE, 0, parent, child, {{0, position, 0}, {0, 0, 0, 1}}, 0};
}

struct Fixture {
    FakeGame game;
    Lifecycle service{game};
    Key a = game.spawn(10000);
    Key b = game.spawn(10001);
    Key c = game.spawn(10002);
    std::vector<Result> results;

    std::vector<Work> step() {
        auto work = service.advance(results);
        results.clear();
        return work;
    }

    void apply(const std::vector<Work>& work, bool submit = true) {
        for (const Work& w : work) {
            check(service.can_execute(w), "scheduled work remains qualified");
            if (submit) {
                auto& body = game.entities[w.child.entity].second;
                if (w.point) {
                    if (w.operation == Operation::Remove) body.point = Component::Absent;
                    else {
                        body.point = Component::Present;
                        body.slot = {w.after.local, w.after.world, w.after.rotation, 0, w.after_slot, 0, 0, w.after.parent};
                    }
                } else if (w.operation == Operation::Remove) body.root = Component::Absent;
                else {
                    body.root = Component::Present;
                    body.bytes = w.after;
                }
            }
            results.push_back({w.handle, w.operation, submit});
        }
    }

    KilnHandle attach(Key parent, Key child) {
        const auto proposal = service.attach(12, root(parent, child));
        check(proposal.state == KILN_ATTACH_PENDING, "accepted attach is pending");
        apply(step());
        apply(step());
        check(service.query(12, proposal.handle).state == KILN_ATTACH_ACTIVE, "only a verified component becomes active");
        return proposal.handle;
    }
};

struct Watch {
    Fixture& fixture;
    uint32_t veto = 0;
    Key to_remove{}, dies_during_end{};
    std::vector<std::pair<uint32_t, KilnHandle>> notices;

    static bool notify(uint32_t phase, const State* s, void* self) {
        auto& watch = *static_cast<Watch*>(self);
        watch.notices.emplace_back(phase, s->handle);
        if (watch.to_remove.entity && phase == KILN_ATTACH_BEFORE_ATTACH) {
            watch.fixture.game.entities.erase(watch.to_remove.entity);
            watch.to_remove = {};
        }
        if (watch.dies_during_end.entity && phase == KILN_ATTACH_BEFORE_END) {
            watch.fixture.game.entities[watch.dies_during_end.entity].second.dead = true;
            watch.dies_during_end = {};
        }
        return phase != watch.veto;
    }

    explicit Watch(Fixture& fixture) : fixture(fixture) {
        check(fixture.service.watch(20, &notify, this) != 0, "observer registered");
    }
};

void graph_and_changes() {
    Fixture f;
    Watch w(f);
    const auto h = f.attach(f.a, f.b);
    check(f.service.attach(12, root(f.b, f.a)).reason == KILN_ATTACH_CYCLE, "refuse reverse edge");
    check(f.service.attach(20, root(f.c, f.b)).reason == KILN_ATTACH_NOT_OWNER, "one owner per child");
    auto untracked = f.c;
    untracked.generation = 0;
    check(f.service.attach(12, root(untracked, f.b)).reason == KILN_ATTACH_STALE, "unenrolled parent is not a seat");
    check(f.service.attach(12, root(f.b, untracked)).reason == KILN_ATTACH_STALE, "unenrolled child cannot be carried");
    auto foreign_world = f.c;
    ++foreign_world.world;
    check(f.service.attach(12, root(foreign_world, f.b)).reason == KILN_ATTACH_WORLD_MISMATCH, "refuse another world");
    check(f.service.update(12, h, {{2, 3, 4}, {0, 0, 0, 1}}).state == KILN_ATTACH_PENDING, "stage offset update");
    check(f.service.query(12, h).relation.offset.position[1] == 1, "query returns confirmed offset");
    f.apply(f.step());
    f.apply(f.step());
    check(f.service.query(12, h).relation.offset.position[1] == 3, "changed offset becomes visible after confirmation");
    check(w.notices.back().first == KILN_ATTACH_UPDATED, "confirmed updates notify");

    w.veto = KILN_ATTACH_BEFORE_ATTACH;
    check(f.service.attach(12, root(f.c, f.b)).reason == KILN_ATTACH_VETOED, "replacement attach veto returned");
    check(f.service.query(12, h).state == KILN_ATTACH_ACTIVE, "veto leaves old link active");
    w.veto = 0;
    const auto replacement = f.service.attach(12, root(f.c, f.b));
    check(replacement.handle != h && replacement.state == KILN_ATTACH_PENDING, "replacement gets a new handle");
    f.apply(f.step());
    f.apply(f.step());
    check(w.notices[w.notices.size() - 3] == std::pair<uint32_t, KilnHandle>{KILN_ATTACH_BEFORE_ATTACH, replacement.handle}, "before attach precedes replacement");
    check(w.notices[w.notices.size() - 2] == std::pair<uint32_t, KilnHandle>{KILN_ATTACH_FINAL_END, h}, "old end precedes new attach");
    check(w.notices.back() == std::pair<uint32_t, KilnHandle>{KILN_ATTACH_ATTACHED, replacement.handle}, "new handle becomes active");
    check(f.service.end(12, h).reason == KILN_ATTACH_STALE, "delayed end cannot detach replacement");
    check(f.service.query(12, replacement.handle).state == KILN_ATTACH_ACTIVE, "replacement remains active");
}

// A system hook on the tick thread may end a relation while the program worker
// checks its permit. The first check can win or lose, but must not race (TSan).
void concurrent_cancellation() {
    Fixture f;
    const auto handle = f.service.attach(12, root(f.a, f.b)).handle;
    const auto work = f.step();
    check(work.size() == 1, "the pending relation has a worker permit");
    std::thread worker([&] { (void)f.service.can_execute(work.front()); });
    const auto result = f.service.force_end(12, handle);
    worker.join();
    check(result.state == KILN_ATTACH_ENDING && !f.service.can_execute(work.front()),
          "cancellation withdraws the worker permit");
}

void cancel_replacement() {
    Fixture f;
    Watch w(f);
    const auto original = f.attach(f.a, f.b);
    auto next = f.service.attach(12, root(f.c, f.b)).handle;
    const auto work = f.step();
    check(work.size() == 1 && work.front().handle == next, "staged replacement has its own work");
    check(f.service.force_end(20, next).reason == KILN_ATTACH_NOT_OWNER, "only the owner can cancel replacement");
    check(f.service.end(12, next).reason == KILN_ATTACH_BUSY, "voluntary end waits for the proposed write");
    check(f.service.force_end(12, next).state == KILN_ATTACH_ENDING, "force cancels a staged replacement");
    check(!f.service.can_execute(work.front()) && f.step().empty(), "cancelled replacement cannot write");
    check(f.service.query(12, next).reason == KILN_ATTACH_FORCED &&
          f.service.query(12, original).state == KILN_ATTACH_ACTIVE, "cancelling an unwritten proposal preserves the old link");

    next = f.service.attach(12, root(f.c, f.b)).handle;
    f.apply(f.step());
    check(f.service.force_end(12, next).state == KILN_ATTACH_ENDING, "force after write before confirmation");
    f.apply(f.step());
    f.step();
    check(f.service.query(12, next).state == KILN_ATTACH_ENDED &&
          f.service.query(12, next).reason == KILN_ATTACH_FORCED &&
          f.service.query(12, original).reason == KILN_ATTACH_REPLACED, "the written replacement is removed");
    check(f.game.entities[f.b.entity].second.root == Component::Absent, "cancelled bytes cannot linger");
    for (const auto& [phase, handle] : w.notices)
        check(phase != KILN_ATTACH_ATTACHED || handle != next, "cancelled replacement never emits Attached");
}

void validation_and_retirement() {
    Fixture f;
    Watch w(f);
    auto p = root(f.a, f.b);
    p.flags = 0;
    check(f.service.attach(12, p).reason == KILN_ATTACH_INVALID, "root requires explicit inheritance");
    p = root(f.a, f.b);
    p.offset.orientation[3] = 0;
    check(f.service.attach(12, p).reason == KILN_ATTACH_INVALID, "refuse invalid quaternion");
    p = root(f.a, f.b);
    p.target = KILN_ATTACH_TARGET_POINT;
    p.flags = 0;
    check(f.service.attach(12, p).reason == KILN_ATTACH_POINT_UNAVAILABLE, "point readiness is independent");
    const auto h = f.attach(f.a, f.b);
    w.to_remove = f.c;
    check(f.service.attach(12, root(f.c, f.b)).reason == KILN_ATTACH_PARENT_GONE, "recheck parent after veto calls");
    check(f.service.query(12, h).state == KILN_ATTACH_ACTIVE, "failed revalidation preserves old link");

    w.veto = KILN_ATTACH_BEFORE_END;
    check(f.service.end(12, h).reason == KILN_ATTACH_VETOED, "veto elective end");
    f.game.entities[f.b.entity].second.dead = true;
    f.apply(f.step());
    check(f.service.query(12, h).state == KILN_ATTACH_ENDING, "death forces removal");
    f.apply(f.step());
    check(f.service.query(12, h).reason == KILN_ATTACH_CHILD_DIED, "final child death reason");
    const auto count = w.notices.size();
    f.apply(f.step());
    check(w.notices.size() == count, "one final end");
}

void stale_work_and_unknown_bytes() {
    Fixture f;
    const auto p = f.service.attach(12, root(f.a, f.b));
    auto work = f.step();
    check(work.size() == 1, "an add was scheduled");
    check(f.service.end(12, p.handle).state == KILN_ATTACH_ENDING, "cancel pending relation");
    check(!f.service.can_execute(work.front()), "a stale pending add cannot run");

    auto& body = f.game.entities[f.b.entity].second;
    body.root = Component::Present;
    body.bytes = work[0].after; // Native code independently installed these bytes.
    check(f.step().empty(), "never remove a matching native relation that Kiln didn't install");
    check(f.service.query(12, p.handle).state == KILN_ATTACH_ENDED, "pending cancellation is terminal");

    const Key fresh = f.game.spawn(f.b.entity);
    f.game.entities[f.b.entity].first.generation = 2;
    check(f.service.attach(12, root(f.a, fresh)).reason == KILN_ATTACH_CHILD_GONE, "reject exact old generation even if entity ID is reused");
}

void guarded_child() {
    Fixture f;
    Watch w(f);
    const auto player = f.game.spawn(16, true);
    check(f.service.attach(12, root(f.a, player)).reason == KILN_ATTACH_GUARD_UNAVAILABLE, "deny direct player carry without trusted guard");
    FakeGame::current = &f.game;
    const auto h = f.attach(f.a, player);
    check(f.game.begun == 1, "protect before installing a player relation");
    check(f.service.attach(12, root(f.c, player)).reason == KILN_ATTACH_GUARD_UNAVAILABLE, "guard cannot be transferred by generic reparent");
    f.game.allow_exit = false;
    check(f.service.end(12, h).reason == KILN_ATTACH_GUARD_UNAVAILABLE, "the test guard can refuse a voluntary request");
    f.game.entities[player.entity].first.player_session = 444;
    f.apply(f.step());
    check(f.game.preparing == 2 && f.game.completed == 1 && f.game.final_reason == KILN_ATTACH_DISCONNECTED,
          "disconnect forces guard handoff and closes old incarnation");
    check(f.service.query(12, h).state == KILN_ATTACH_ENDED, "old relation cannot survive rejoin");
    FakeGame::current = nullptr;
}

void guarded_losses() {
    Fixture f;
    FakeGame::current = &f.game;
    const auto rider = f.game.spawn(16, true);
    const auto parent = f.game.spawn(15, true);
    auto handle = f.attach(parent, rider);
    f.game.inside_system = true;
    check(f.service.force_end(12, handle).state == KILN_ATTACH_ENDING,
          "a force request in a system callback immediately ends carry authority");
    f.game.inside_system = false;
    auto removal = f.step();
    check(f.game.preparing == 1 && f.game.final_reason == KILN_ATTACH_FORCED && removal.size() == 1,
          "the next Pre prepares recovery before scheduling the forced removal");
    f.apply(removal);
    f.step();
    check(f.game.completed == 1 && f.game.preparing == 1, "the deferred handoff runs once");

    handle = f.attach(parent, rider);
    f.game.entities[parent.entity].first.player_session++;
    f.apply(f.step());
    check(f.game.final_reason == KILN_ATTACH_PARENT_GONE, "parent disconnect must keep the living rider in recovery");
    f.step();
    check(f.service.query(12, handle).reason == KILN_ATTACH_PARENT_GONE, "disconnected target is a lost parent");

    // A target lost during End or Update cannot keep carry authority until the next Pre. A voluntary
    // veto has no jurisdiction over that loss, even when the target comes back before the next step.
    Watch watch(f);
    auto& target = f.game.entities[f.a.entity].second;
    handle = f.attach(f.a, rider);
    target.dead = true;
    watch.veto = KILN_ATTACH_BEFORE_END;
    check(f.service.end(12, handle).reason == KILN_ATTACH_PARENT_DIED &&
          f.service.query(12, handle).state == KILN_ATTACH_ENDING && f.game.final_reason == KILN_ATTACH_PARENT_DIED,
          "voluntary veto cannot retain a dead mount");
    target.dead = false;
    f.apply(f.step());
    f.step();
    handle = f.attach(f.a, rider);
    watch.dies_during_end = rider;
    check(f.service.end(12, handle).reason == KILN_ATTACH_CHILD_DIED &&
          f.service.query(12, handle).state == KILN_ATTACH_ENDING && f.game.final_reason == KILN_ATTACH_CHILD_DIED,
          "a veto cannot hide a terminal loss during the callback");
    f.game.entities[rider.entity].second.dead = false;
    watch.veto = 0;
    f.apply(f.step());
    f.step();
    handle = f.attach(f.a, rider);
    target.dead = true;
    check(f.service.update(12, handle, root(f.a, rider).offset).reason == KILN_ATTACH_PARENT_DIED &&
          f.service.query(12, handle).state == KILN_ATTACH_ENDING, "lost target during offset change revokes now");
    target.dead = false;
    f.apply(f.step());
    f.step();
    handle = f.attach(f.a, rider);
    check(f.service.end(12, handle).reason == KILN_ATTACH_VOLUNTARY, "local exit starts before target loss");
    target.dead = true;
    f.game.guard_valid = false; // the voluntary request has already withdrawn write authority
    f.apply(f.step());
    check(f.game.final_reason == KILN_ATTACH_PARENT_DIED, "the pending exit records target loss");
    f.game.guard_valid = true;
    target.dead = false;
    f.step();

    handle = f.attach(f.a, rider);
    f.service.end(12, handle);
    f.game.owner = false;
    f.game.guard_valid = false;
    f.apply(f.step());
    check(f.game.final_reason == KILN_ATTACH_OWNER_UNLOADED, "the pending exit records owner unload");
    f.step();
    check(f.service.query(12, handle).reason == KILN_ATTACH_OWNER_UNLOADED, "the terminal receipt records unload");
    f.game.guard_valid = f.game.owner = true;

    handle = f.attach(f.a, rider);
    f.service.end(12, handle);
    check(f.service.force_end(12, handle).reason == KILN_ATTACH_FORCED, "the pending exit records a later forced end");
    auto& child = f.game.entities[rider.entity].second;
    child.dead = true;
    f.game.owner = false;
    f.apply(f.step());
    check(f.game.final_reason == KILN_ATTACH_CHILD_DIED, "death wins over pending forced removal and unload");
    child.dead = false;
    f.step();
    check(f.service.query(12, handle).reason == KILN_ATTACH_CHILD_DIED, "same-session respawn cannot resume recovery");
    f.game.owner = true;
    handle = f.attach(f.a, rider);
    child.dead = true;
    check(f.service.force_end(12, handle).reason == KILN_ATTACH_CHILD_DIED, "forced request observes terminal death now");
    child.dead = false;
    f.apply(f.step());
    f.step();

    auto request = root(f.a, rider);
    request.target = KILN_ATTACH_TARGET_POINT;
    request.flags = 0;
    f.game.slots[f.a.entity] = 1;
    f.game.qualified_rider = rider;
    handle = f.service.attach(12, request).handle;
    f.apply(f.step());
    f.step();
    const auto installed = child;
    child = {}; // An unreadable entity has no point snapshot, even though point defaults to Absent.
    const auto completed = f.game.completed;
    check(f.step().empty() && f.service.query(12, handle).state == KILN_ATTACH_ENDING &&
          f.game.completed == completed, "unknown point identity is not proof of removal");
    child = installed;
    f.apply(f.step());
    f.step();
    check(child.point == Component::Absent && f.game.completed == completed + 1, "remove the recovered point before handoff");
    FakeGame::current = nullptr;
}

void classification_drift() {
    Fixture f;
    const auto h = f.attach(f.a, f.b);
    f.game.entities[f.b.entity].second.player = true;
    f.apply(f.step());
    check(f.service.query(12, h).state == KILN_ATTACH_ENDING,
          "a child that starts reporting player data cannot retain an unguarded relation");
    f.apply(f.step());
    check(f.service.query(12, h).reason == KILN_ATTACH_GUARD_UNAVAILABLE, "classifier drift ends the relation");
}

void guard_must_survive_to_write_and_confirmation() {
    Fixture f;
    Watch watch(f);
    FakeGame::current = &f.game;
    const auto player = f.game.spawn(16, true);
    const auto initial = f.service.attach(12, root(f.a, player));
    auto work = f.step();
    check(work.size() == 1, "prepare a guarded add");
    f.game.guard_valid = false;
    check(!f.service.can_execute(work.front()), "revoked guard prevents the queued add");
    f.step();
    check(f.service.query(12, initial.handle).state == KILN_ATTACH_ENDED, "refused add hands protection to recovery");

    f.game.guard_valid = true;
    const auto pending = f.service.attach(12, root(f.a, player));
    f.apply(f.step());
    f.game.guard_valid = false;
    work = f.step();
    check(work.size() == 1 && work.front().operation == Operation::Remove, "remove an installed but newly unqualified attachment");
    for (const auto& [phase, handle] : watch.notices)
        check(phase != KILN_ATTACH_ATTACHED || handle != pending.handle, "never publish activation after protection expired");
    f.apply(work);
    f.step();

    f.game.guard_valid = true;
    const auto active = f.attach(f.a, player);
    check(f.service.update(12, active, {{2, 3, 4}, {0, 0, 0, 1}}).state == KILN_ATTACH_PENDING, "prepare a guarded update");
    work = f.step();
    check(work.size() == 1 && work.front().operation == Operation::Write, "stage a guarded write");
    f.game.guard_valid = false;
    check(!f.service.can_execute(work.front()), "revoked guard prevents the queued write");
    FakeGame::current = nullptr;
}

void world_stop_delivers_final_notices_without_another_step() {
    Fixture f;
    Watch watch(f);
    FakeGame::current = &f.game;
    const auto player = f.game.spawn(16, true);
    const auto active = f.attach(f.a, player);
    const auto pending = f.service.attach(12, root(f.a, f.b)).handle;
    const auto work = f.step();
    check(work.size() == 1, "one pending add exists at world stop");
    f.service.world_stopping();
    check(f.service.idle() && !f.service.can_execute(work.front()), "stop invalidates pending component commands now");
    check(f.service.query(12, active).reason == KILN_ATTACH_WORLD_ENDED &&
          f.service.query(12, pending).reason == KILN_ATTACH_WORLD_ENDED, "stop terminates active and pending handles");
    check(f.game.preparing == 1 && f.game.completed == 1, "stop hands the live guard off exactly once");
    const auto last = watch.notices.size();
    check(last >= 2 && watch.notices[last - 2].first == KILN_ATTACH_FINAL_END &&
          watch.notices[last - 1].first == KILN_ATTACH_FINAL_END, "both final notices are delivered immediately");
    f.service.world_stopping();
    check(watch.notices.size() == last, "repeated stop emits nothing");
    FakeGame::current = nullptr;
}

void unreadable_child_keeps_protected_teardown_pending(bool identity) {
    Fixture f;
    FakeGame::current = &f.game;
    const auto player = f.game.spawn(16, true);
    const auto handle = f.attach(f.a, player);
    auto& body = f.game.entities[player.entity].second;
    if (identity) body.identity = Identity::Unknown;
    body.root = Component::Unknown;
    check(f.step().empty(), "unknown identity must prevent a component removal");
    check(f.service.query(12, handle).state == KILN_ATTACH_ENDING, "unknown ownership ends active control");
    check(f.game.preparing == 1 && f.game.completed == 0, "protective recovery waits for verified removal");
    body.identity = Identity::Alive;
    body.root = Component::Present;
    f.apply(f.step());
    f.step();
    check(f.game.completed == 1 && f.game.final_reason == KILN_ATTACH_CAPABILITY_LOST,
          "exact identity restored, owned component removed, teardown completed");
    FakeGame::current = nullptr;
}

void unload_and_loss() {
    Fixture f;
    Watch w(f);
    const auto h = f.attach(f.a, f.b);
    f.game.owner = false;
    f.apply(f.step(), false); // command buffer full on first attempt
    check(f.service.query(12, h).state == KILN_ATTACH_ENDING, "unload retires active relation");
    f.apply(f.step());
    f.apply(f.step());
    check(f.service.query(12, h).reason == KILN_ATTACH_OWNER_UNLOADED, "unload final reason");

    f.game.owner = true;
    const auto next = f.attach(f.a, f.b);
    f.game.on = false;
    f.apply(f.step());
    f.apply(f.step());
    check(f.service.query(12, next).reason == KILN_ATTACH_CAPABILITY_LOST, "loss permits mandatory cleanup");
    check(f.service.attach(12, root(f.a, f.c)).reason == KILN_ATTACH_CAPABILITY_LOST, "loss refuses new writes");
}

void forced_end_is_owner_bound_and_non_vetoable() {
    Fixture f;
    Watch watch(f);
    FakeGame::current = &f.game;
    const auto rider = f.game.spawn(16, true);
    const auto handle = f.attach(f.a, rider);
    watch.veto = KILN_ATTACH_BEFORE_END;
    check(f.service.end(12, handle).reason == KILN_ATTACH_VETOED, "the voluntary end can be vetoed");
    check(f.service.force_end(20, handle).reason == KILN_ATTACH_NOT_OWNER, "another mod cannot force this relation");
    check(f.service.force_end(12, handle).state == KILN_ATTACH_ENDING, "forced end starts mandatory teardown");
    check(f.game.preparing == 1 && f.game.final_reason == KILN_ATTACH_FORCED, "forced end reaches the core recovery path");
    f.apply(f.step());
    f.step();
    check(f.service.force_end(12, handle).state == KILN_ATTACH_ENDED, "repeated end returns the same terminal result");
    check(f.game.completed == 1 && f.game.final_reason == KILN_ATTACH_FORCED, "recovery is completed once");
    FakeGame::current = nullptr;
}

void chosen_exits() {
    // Each exit of a rider, with a veto and without one. NORMAL goes to the guard as end does; the others as chosen.
    for (const uint32_t exit : {KILN_ATTACH_EXIT_NORMAL, KILN_ATTACH_EXIT_SAFE_FALL, KILN_ATTACH_EXIT_LET_GO}) {
        Fixture f;
        Watch watch(f);
        FakeGame::current = &f.game;
        const auto rider = f.game.spawn(16, true);
        const auto handle = f.attach(f.a, rider);
        watch.veto = KILN_ATTACH_BEFORE_END;
        check(f.service.end_as(12, handle, exit).reason == KILN_ATTACH_VETOED, "a watch can veto any exit");
        check(!f.game.preparing && f.service.query(12, handle).state == KILN_ATTACH_ACTIVE, "a vetoed exit changes nothing");
        watch.veto = 0;
        check(f.service.end_as(20, handle, exit).reason == KILN_ATTACH_NOT_OWNER, "only the owner chooses an exit");
        const auto ending = f.service.end_as(12, handle, exit);
        check(ending.state == KILN_ATTACH_ENDING && ending.reason == KILN_ATTACH_VOLUNTARY, "every exit is a voluntary end");
        check(f.game.preparing == 1 && f.game.exits == (exit != KILN_ATTACH_EXIT_NORMAL ? 1u : 0u) &&
                  (!f.game.exits || f.game.last_exit == exit),
              "the guard learns the chosen exit");
        check(f.service.end_as(12, handle, exit).state == KILN_ATTACH_ENDING && f.game.preparing == 1, "a repeat is harmless");
        f.apply(f.step());
        f.step();
        check(f.service.query(12, handle).state == KILN_ATTACH_ENDED && f.game.completed == 1 &&
                  f.game.final_reason == KILN_ATTACH_VOLUNTARY,
              "the exit completes once");
        FakeGame::current = nullptr;
    }
    {
        // During a pending update: busy, and nothing is prepared. A guard that refuses keeps the relation.
        Fixture f;
        FakeGame::current = &f.game;
        const auto rider = f.game.spawn(16, true);
        const auto handle = f.attach(f.a, rider);
        check(f.service.update(12, handle, {{2, 3, 4}, {0, 0, 0, 1}}).state == KILN_ATTACH_PENDING, "stage an update");
        check(f.service.end_as(12, handle, KILN_ATTACH_EXIT_SAFE_FALL).reason == KILN_ATTACH_BUSY && !f.game.preparing,
              "an exit waits for the update");
        f.apply(f.step());
        f.apply(f.step());
        check(f.service.end_as(12, handle, 3).reason == KILN_ATTACH_INVALID && !f.game.preparing, "an unknown exit is refused");
        f.game.allow_exit = false;
        check(f.service.end_as(12, handle, KILN_ATTACH_EXIT_LET_GO).reason == KILN_ATTACH_GUARD_UNAVAILABLE &&
                  f.service.query(12, handle).state == KILN_ATTACH_ACTIVE,
              "a guard that refuses the exit keeps the rider seated");
        f.game.allow_exit = true;
        // A lost mount is not the rider's choice: the forced exit, whatever was asked for.
        f.game.entities[f.a.entity].second.dead = true;
        f.service.end_as(12, handle, KILN_ATTACH_EXIT_LET_GO);
        check(f.service.query(12, handle).state == KILN_ATTACH_ENDING && !f.game.exits &&
                  f.game.final_reason == KILN_ATTACH_PARENT_DIED,
              "a dead mount forces the exit");
        FakeGame::current = nullptr;
    }
    {
        // A guard table without prepare_exit: the normal exit only; anything else ends nothing.
        Fixture f;
        FakeGame::current = &f.game;
        f.game.trimmed = f.game.guard;
        f.game.trimmed.header.size = offsetof(KilnAttachmentSafetyApi, prepare_exit);
        f.game.use_trimmed = true;
        const auto rider = f.game.spawn(16, true);
        const auto handle = f.attach(f.a, rider);
        for (const uint32_t exit : {KILN_ATTACH_EXIT_SAFE_FALL, KILN_ATTACH_EXIT_LET_GO})
            check(f.service.end_as(12, handle, exit).reason == KILN_ATTACH_GUARD_UNAVAILABLE && !f.game.preparing &&
                      f.service.query(12, handle).state == KILN_ATTACH_ACTIVE,
                  "a short guard table ends nothing");
        check(f.service.end_as(12, handle, KILN_ATTACH_EXIT_NORMAL).state == KILN_ATTACH_ENDING && f.game.preparing == 1,
              "the normal exit needs no more than end");
        FakeGame::current = nullptr;
    }
    {
        // Without a rider there is no guard: each exit is a plain end.
        Fixture f;
        const auto handle = f.attach(f.a, f.b);
        const auto ending = f.service.end_as(12, handle, KILN_ATTACH_EXIT_LET_GO);
        check(ending.state == KILN_ATTACH_ENDING && ending.reason == KILN_ATTACH_VOLUNTARY, "a creature child just detaches");
    }
}

// Who sits on whom, as the step that advance() has just prepared finds it (rider_pairs).
std::vector<std::pair<KilnEntity, KilnEntity>> pairs_of(const Fixture& f) {
    std::vector<std::pair<KilnEntity, KilnEntity>> out;
    for (const auto& pair : f.service.seated()) out.emplace_back(pair.rider, pair.mount);
    return out;
}

void seated_riders() {
    using Pairs = std::vector<std::pair<KilnEntity, KilnEntity>>;
    {
        // From the first step with the seat in the engine to the last one with it.
        Fixture f;
        FakeGame::current = &f.game;
        const auto rider = f.game.spawn(16, true);
        const auto proposal = f.service.attach(12, root(f.a, rider));
        const auto add = f.step();
        check(pairs_of(f).empty(), "no seat in the engine yet: no pair");
        f.apply(add);
        check(f.step().empty() && pairs_of(f) == Pairs{{16, f.a.entity}}, "a pair from the first step with the seat");
        f.step();
        check(pairs_of(f) == Pairs{{16, f.a.entity}}, "and in every step after it");
        // Move: the offset changes, the seat stays.
        f.service.update(12, proposal.handle, {{2, 3, 4}, {0, 0, 0, 1}});
        const auto write = f.step();
        check(write.size() == 1 && pairs_of(f) == Pairs{{16, f.a.entity}}, "Move keeps the pair while it is written");
        f.apply(write);
        f.step();
        check(pairs_of(f) == Pairs{{16, f.a.entity}}, "and after it");
        FakeGame::current = nullptr;
    }
    // Every way out of the seat. `at_once`: the seat is no longer there in the step that learns of it.
    struct Way {
        const char* name;
        void (*leave)(Fixture&, Key rider, KilnHandle);
        bool at_once;
    };
    const Way ways[] = {
        {"a normal end", [](Fixture& f, Key, KilnHandle h) { f.service.end(12, h); }, false},
        {"EndAs, safe fall", [](Fixture& f, Key, KilnHandle h) { f.service.end_as(12, h, KILN_ATTACH_EXIT_SAFE_FALL); }, false},
        {"EndAs, let go", [](Fixture& f, Key, KilnHandle h) { f.service.end_as(12, h, KILN_ATTACH_EXIT_LET_GO); }, false},
        {"a forced end", [](Fixture& f, Key, KilnHandle h) { f.service.force_end(12, h); }, false},
        {"the rider's death", [](Fixture& f, Key r, KilnHandle) { f.game.entities[r.entity].second.dead = true; }, false},
        {"the mount's death", [](Fixture& f, Key, KilnHandle) { f.game.entities[f.a.entity].second.dead = true; }, false},
        {"the mount's end", [](Fixture& f, Key, KilnHandle) { f.game.entities.erase(f.a.entity); }, false},
        {"a mod that unloads", [](Fixture& f, Key, KilnHandle) { f.game.owner = false; }, false},
        {"a leaving player", [](Fixture& f, Key r, KilnHandle) { ++f.game.entities[r.entity].first.player_session; }, true},
        {"a seat the game took away", [](Fixture& f, Key r, KilnHandle) { f.game.entities[r.entity].second.root = Component::Absent; }, true},
    };
    for (const Way& way : ways) {
        Fixture f;
        FakeGame::current = &f.game;
        const auto rider = f.game.spawn(16, true);
        const auto handle = f.attach(f.a, rider);
        f.step();
        check(pairs_of(f) == Pairs{{16, f.a.entity}}, way.name);
        way.leave(f, rider, handle);
        const auto removal = f.step();
        check(pairs_of(f) == (way.at_once ? Pairs{} : Pairs{{16, f.a.entity}}), way.name);
        f.apply(removal);
        f.step();
        check(pairs_of(f).empty(), way.name);
        FakeGame::current = nullptr;
    }
    {
        Fixture f;
        FakeGame::current = &f.game;
        const auto rider = f.game.spawn(16, true);
        f.attach(f.a, rider);
        f.step();
        f.service.world_stopping();
        check(pairs_of(f).empty(), "a stopping world holds nobody");
        FakeGame::current = nullptr;
    }
    {
        // Three riders on one mount, and a creature that is carried: only the players are riders.
        Fixture f;
        FakeGame::current = &f.game;
        f.game.any_rider = true;
        const auto first = f.game.spawn(18, true), second = f.game.spawn(16, true), third = f.game.spawn(17, true);
        const auto handle = f.attach(f.a, first);
        f.attach(f.a, second);
        f.attach(f.a, third);
        f.attach(f.a, f.b);
        f.attach(f.b, f.c);
        f.step();
        auto pairs = pairs_of(f);
        std::sort(pairs.begin(), pairs.end());
        check(pairs == Pairs{{16, f.a.entity}, {17, f.a.entity}, {18, f.a.entity}}, "three riders, no carried creature");
        f.apply(f.step());
        f.service.end(12, handle);
        f.apply(f.step());
        f.step();
        check(pairs_of(f).size() == 2, "one gets off: the other two stay");
        FakeGame::current = nullptr;
    }
}

// A teleport of a seated player. The step the test plays between two steps of the service: the game teleports, the seat
// lets go of the rider it moved (rider_departures.h, its own test), and the next Pre is told.
struct Ride : Fixture {
    Key rider = game.spawn(16, true);
    bool point;
    KilnHandle handle = 0;

    explicit Ride(bool point) : point(point) {
        FakeGame::current = &game;
        game.slots[a.entity] = 1;
        handle = service.attach(12, request()).handle;
        apply(step());
        apply(step());
        check(state().state == KILN_ATTACH_ACTIVE, "the rider sits");
    }
    ~Ride() { FakeGame::current = nullptr; }

    Request request() const {
        auto r = root(a, rider);
        if (point) r.target = KILN_ATTACH_TARGET_POINT, r.flags = 0;
        return r;
    }
    State state() { return service.query(12, handle); }
    Body& body() { return game.entities[rider.entity].second; }
    bool takes(uint32_t clock) {
        const auto riders = service.leaving(clock);
        check(riders.empty() || (riders.size() == 1 && riders[0].child.entity == rider.entity &&
              riders[0].parent == a.entity && riders[0].point == point), "the rider, their creature and the kind of seat");
        return !riders.empty();
    }
    void teleported() {
        (point ? body().slot.parent : body().bytes.parent) = kNobody;
        game.calls.erase(rider.entity);
        service.left(rider.entity);
    }
    void over(uint32_t reason) {
        apply(step());
        step();
        check(state().state == KILN_ATTACH_ENDED && state().reason == reason && game.completed == 1 &&
              body().component(point) == Component::Absent, "the seat is gone and the relation has ended");
    }
};

void teleported_riders() {
    constexpr Call wanted{true, false, false}, home{true, false, true}, by_mod{true, true, true}, countdown{false, false, true};
    for (const bool point : {false, true}) {
        {
            Ride r(point);
            check(!r.takes(100), "nobody calls the rider away");
            r.game.calls[r.rider.entity] = wanted;
            check(r.takes(101) && r.takes(102), "a teleport takes the rider, however many steps it waits");
            check(r.step().empty() && r.state().state == KILN_ATTACH_ACTIVE && !r.game.preparing,
                  "until the game has applied it the rider stays seated");
            // A mod cancelled it, in whatever order the mods run: the game never applied it.
            r.game.calls.erase(r.rider.entity);
            check(!r.takes(103) && r.step().empty() && r.state().state == KILN_ATTACH_ACTIVE && !r.game.preparing,
                  "a cancelled teleport leaves the rider on the seat");
            check(pairs_of(r).size() == 1, "and in the pair with their creature");

            r.game.calls[r.rider.entity] = wanted;
            check(r.takes(104), "the next one");
            r.teleported();
            check(r.state().state == KILN_ATTACH_ENDING && r.state().reason == KILN_ATTACH_VOLUNTARY && r.game.preparing == 1 &&
                  r.game.last_exit == KILN_ATTACH_EXIT_TELEPORTED, "the ride ends as if the rider had got off");
            check(!r.takes(105), "a rider who left is not called away again");
            const auto removal = r.step();
            check(removal.size() == 1 && removal[0].operation == Operation::Remove && removal[0].point == point &&
                  pairs_of(r).empty(), "the seat's component goes, and the rider is in no pair any more");
            check(r.service.can_execute(removal[0]), "the removal knows what the seat looks like now");
            r.apply(removal);
            r.step();
            check(r.state().state == KILN_ATTACH_ENDED && r.state().reason == KILN_ATTACH_VOLUNTARY &&
                  r.game.completed == 1 && r.game.preparing == 1 && r.game.final_reason == KILN_ATTACH_VOLUNTARY, "ended, once");
        }
        {
            // The game's return home: seated through the countdown, the second until it teleports, and its teleport.
            Ride r(point);
            r.game.calls[r.rider.entity] = countdown;
            check(!r.takes(100), "the countdown is over");
            r.game.calls.erase(r.rider.entity);
            for (uint32_t clock = 101; clock <= 160; ++clock) check(!r.takes(clock), "the game prepares its teleport");
            r.game.calls[r.rider.entity] = wanted;
            for (uint32_t clock = 161; clock <= 400; ++clock) check(!r.takes(clock), "its teleport, for as long as it waits");
            check(r.step().empty() && r.state().state == KILN_ATTACH_ACTIVE, "the return home ends no ride");
            r.game.calls.erase(r.rider.entity);
            for (uint32_t clock = 401; clock <= 521; ++clock) check(!r.takes(clock), "nothing to take");
            r.game.calls[r.rider.entity] = wanted;
            check(r.takes(522), "two seconds later a teleport is a wanted one again");
        }
        {
            Ride r(point);
            r.game.calls[r.rider.entity] = home;
            check(!r.takes(~0u) && !r.takes(0), "the return home, also while the clock wraps around");
            r.game.calls[r.rider.entity] = by_mod;
            check(r.takes(1), "a mod's or a command's teleport counts at any time");
            r.teleported();
            r.over(KILN_ATTACH_VOLUNTARY);
        }
        {
            // The end was already under way, with its removal planned for the step of the teleport.
            Ride r(point);
            r.service.end(12, r.handle);
            const auto removal = r.step();
            check(removal.size() == 1, "the removal is planned");
            r.game.calls[r.rider.entity] = wanted;
            check(r.takes(100), "the seat is still there in this step, and would put the rider back");
            r.teleported();
            check(r.game.preparing == 1 && r.state().state == KILN_ATTACH_ENDING, "it doesn't end twice");
            check(!r.service.can_execute(removal[0]), "the removal doesn't know this seat any more");
            r.over(KILN_ATTACH_VOLUNTARY);
        }
        {
            // An offset change planned for the same step.
            Ride r(point);
            r.service.update(12, r.handle, {{2, 3, 4}, {0, 0, 0, 1}});
            const auto write = r.step();
            r.game.calls[r.rider.entity] = wanted;
            check(write.size() == 1 && r.takes(100), "called away with a change under way");
            r.teleported();
            check(!r.service.can_execute(write[0]), "the change isn't written any more");
            r.over(KILN_ATTACH_VOLUNTARY);
        }
        {
            Ride r(point);
            r.game.calls[r.rider.entity] = wanted;
            r.takes(100);
            r.game.allow_exit = false;
            r.teleported();
            r.over(KILN_ATTACH_CAPABILITY_LOST);
        }
        {
            // An older provider without prepare_exit.
            Ride r(point);
            r.game.trimmed = r.game.guard;
            r.game.trimmed.header.size = offsetof(KilnAttachmentSafetyApi, prepare_exit);
            r.game.use_trimmed = true;
            r.service.end(12, r.handle);
            r.over(KILN_ATTACH_VOLUNTARY);
            r.handle = r.service.attach(12, r.request()).handle;
            r.apply(r.step());
            r.apply(r.step());
            r.teleported();
            check(!r.game.exits && r.game.preparing == 2 && r.state().reason == KILN_ATTACH_VOLUNTARY, "it ends the plain way");
            r.apply(r.step());
            r.step();
        }
        {
            // Boarding: a seat put on in the step of a teleport would undo it.
            Fixture f;
            FakeGame::current = &f.game;
            f.game.slots[f.a.entity] = 1;
            const auto rider = f.game.spawn(16, true);
            auto request = root(f.a, rider);
            if (point) request.target = KILN_ATTACH_TARGET_POINT, request.flags = 0;
            const auto boarding = f.service.attach(12, request).handle;
            f.game.calls[rider.entity] = wanted;
            check(f.step().empty() && f.service.leaving(100).empty() &&
                  f.service.query(12, boarding).state == KILN_ATTACH_PENDING, "boarding waits for the teleport");
            f.game.calls.erase(rider.entity);
            f.apply(f.step());
            f.step();
            check(f.service.query(12, boarding).state == KILN_ATTACH_ACTIVE, "and goes on after it");
            FakeGame::current = nullptr;
        }
    }
    {
        // Two riders: only the one who is teleported gets off. A carried creature keeps 0.2.0-dev.33.27's behaviour.
        Fixture f;
        FakeGame::current = &f.game;
        f.game.any_rider = true;
        const auto first = f.game.spawn(16, true), second = f.game.spawn(17, true);
        f.attach(f.a, first);
        const auto stays = f.attach(f.a, second);
        f.attach(f.a, f.b);
        f.game.calls[first.entity] = f.game.calls[f.b.entity] = wanted;
        const auto riders = f.service.leaving(100);
        check(riders.size() == 1 && riders[0].child.entity == first.entity, "one rider, no carried creature");
        f.game.entities[first.entity].second.bytes.parent = kNobody;
        f.service.left(first.entity);
        f.service.left(f.b.entity);
        f.service.left(12345);
        f.apply(f.step());
        f.step();
        check(f.service.query(12, stays).state == KILN_ATTACH_ACTIVE && pairs_of(f).size() == 1 &&
              f.game.entities[f.b.entity].second.root == Component::Present, "the others stay");
        FakeGame::current = nullptr;
    }
}

// How high each seat lies above its mount's origin, for the movement step to judge. Read for every step.
void seat_heights() {
    constexpr float unknown = std::numeric_limits<float>::infinity();
    struct Case {
        const char* what;
        float scale, seat, height;
    };
    const Case cases[] = {
        {"the offset's height", 1, 1.56f, 1.56f},
        {"a seat on a bigger mount sits higher", 1.5f, 1.56f, 1.5f * 1.56f},
        {"and on a smaller one lower", 0.5f, 1.56f, 0.5f * 1.56f},
        {"below the origin", 1, -0.2f, -0.2f},
        {"no scale: unknown", 0, 0.5f, unknown},
        {"a scale that is no number: unknown", NAN, 0.5f, unknown},
        {"a scale without end: unknown", INFINITY, 0.5f, unknown},
    };
    for (const Case& c : cases) {
        Fixture f;
        FakeGame::current = &f.game;
        const auto rider = f.game.spawn(16, true);
        f.game.scales[f.a.entity] = c.scale;
        const auto proposal = f.service.attach(12, root(f.a, rider, c.seat));
        f.apply(f.step());
        f.step();
        check(f.service.seated().size() == 1 && f.service.seated()[0].seat == c.height, c.what);
        check(proposal.state == KILN_ATTACH_PENDING, "the seat was taken");
        FakeGame::current = nullptr;
    }
    {
        // A mount whose scale cannot be read.
        Fixture f;
        FakeGame::current = &f.game;
        const auto rider = f.game.spawn(16, true);
        f.service.attach(12, root(f.a, rider, 0.2f));
        f.apply(f.step());
        f.step();
        check(f.service.seated().size() == 1 && f.service.seated()[0].seat == unknown, "unreadable scale: unknown");
        FakeGame::current = nullptr;
    }
    {
        // Moved down and up again: the height follows the seat that is in the engine.
        Fixture f;
        FakeGame::current = &f.game;
        const auto rider = f.game.spawn(16, true);
        f.game.scales[f.a.entity] = 1;
        const auto handle = f.service.attach(12, root(f.a, rider, 1.56f)).handle;
        f.apply(f.step());
        f.step();
        const auto at = [&](float height) { return f.service.seated().size() == 1 && f.service.seated()[0].seat == height; };
        check(at(1.56f), "high");
        f.service.update(12, handle, {{0, 1.0f, 0}, {0, 0, 0, 1}});
        const auto down = f.step();
        check(at(1.56f), "the old seat is still in the engine");
        f.apply(down);
        f.step();
        check(at(1.0f), "moved down");
        f.service.update(12, handle, {{0, 1.56f, 0}, {0, 0, 0, 1}});
        const auto up = f.step();
        check(at(1.0f), "still down while the Move is written");
        f.apply(up);
        f.step();
        check(at(1.56f), "moved up");
        // The mount grows under its rider.
        f.game.scales[f.a.entity] = 2;
        f.step();
        check(at(2 * 1.56f), "the scale of this step");
        FakeGame::current = nullptr;
    }
    {
        // Each rider for itself.
        Fixture f;
        FakeGame::current = &f.game;
        f.game.any_rider = true;
        f.game.scales[f.a.entity] = 1;
        const auto high = f.game.spawn(16, true), low = f.game.spawn(17, true);
        f.service.attach(12, root(f.a, high, 2.6f));
        f.apply(f.step());
        f.service.attach(12, root(f.a, low, 1.56f));
        f.apply(f.step());
        f.step();
        std::map<KilnEntity, float> heights;
        for (const auto& pair : f.service.seated()) heights[pair.rider] = pair.seat;
        check(heights == std::map<KilnEntity, float>{{16, 2.6f}, {17, 1.56f}}, "two riders, each with their own seat");
        FakeGame::current = nullptr;
    }
}

void exact_receipt_can_expire_after_verified_teardown() {
    Fixture f;
    const auto first = f.attach(f.a, f.b);
    f.service.force_end(12, first);
    f.apply(f.step());
    f.step();
    check(f.service.query(12, first).state == KILN_ATTACH_ENDED, "first receipt ends before eviction");
    bool all_admitted = true;
    for (unsigned i = 0; i < 1024; ++i) {
        const auto pending = f.service.attach(12, root(f.a, f.b));
        all_admitted &= pending.state == KILN_ATTACH_PENDING;
        f.service.force_end(12, pending.handle);
        f.step();
    }
    check(all_admitted, "intervening receipts all reached the bounded history");
    const auto replacement = f.attach(f.a, f.b);
    check(f.service.query(12, first).reason == KILN_ATTACH_STALE &&
          f.service.force_end(12, first).reason == KILN_ATTACH_STALE, "evicted exact receipt is stale");
    check(f.service.query(12, replacement).state == KILN_ATTACH_ACTIVE, "an expired handle cannot end the replacement");
}

// L10a: the root relation reaches clients through the game's own EntityAttachment transfer, so the server component is
// what a peer's create or update encodes. These checks pin that state: the latest offset after repeated changes, what a
// late joiner would receive, teardown, and delayed commands from an older revision, handle or child generation.
void root_relation_replication_state() {
    Fixture f;
    const auto h = f.attach(f.a, f.b);
    auto& body = f.game.entities[f.b.entity].second;
    check(body.root == Component::Present && body.bytes.parent == f.a.entity && body.bytes.local[1] == 1,
          "the installed root component names the parent and the requested offset");

    // Changing offsets: one staged change at a time; older work is never executable after a newer revision.
    check(f.service.update(12, h, {{0, 2, 0}, {0, 0, 0, 1}}).state == KILN_ATTACH_PENDING, "first offset change staged");
    check(f.service.update(12, h, {{0, 9, 0}, {0, 0, 0, 1}}).reason == KILN_ATTACH_BUSY,
          "a second change waits for the first confirmation");
    const auto first_write = f.step();
    check(first_write.size() == 1 && first_write.front().operation == Operation::Write &&
          first_write.front().after.local[1] == 2 && first_write.front().before.local[1] == 1,
          "the write replaces the confirmed bytes with the staged offset");
    f.apply(first_write);
    f.step();
    check(f.service.query(12, h).relation.offset.position[1] == 2 && body.bytes.local[1] == 2,
          "the confirmed relation and the replicated component agree");
    check(!f.service.can_execute(first_write.front()), "a confirmed write cannot be replayed");
    for (float y : {3.f, 4.f, 5.f}) {
        check(f.service.update(12, h, {{0.5f, y, 0}, {0, 0, 0, 1}}).state == KILN_ATTACH_PENDING, "next offset staged");
        f.apply(f.step());
        f.step();
    }
    check(!f.service.can_execute(first_write.front()), "an older revision's write stays stale after later changes");

    // Late join: a peer made relevant now encodes the server component, which holds only the latest relation.
    check(body.bytes.parent == f.a.entity && body.bytes.local[0] == 0.5f && body.bytes.local[1] == 5 &&
          body.bytes.rotation[3] == 1, "a late joiner receives the latest offset and parent");
    check(f.service.query(12, h).state == KILN_ATTACH_ACTIVE && f.service.query(12, h).relation.offset.position[1] == 5,
          "the query reports the same latest relation");

    // A write delayed in the engine: staged, submitted, not yet visible, then teardown is requested.
    check(f.service.update(12, h, {{0, 6, 0}, {0, 0, 0, 1}}).state == KILN_ATTACH_PENDING, "late offset staged");
    const auto delayed = f.step();
    check(delayed.size() == 1 && delayed.front().operation == Operation::Write, "late write scheduled");
    f.results.push_back({delayed.front().handle, delayed.front().operation, true}); // accepted, not yet visible
    check(f.service.end(12, h).reason == KILN_ATTACH_BUSY, "voluntary end waits for the staged change");
    check(f.service.force_end(12, h).state == KILN_ATTACH_ENDING, "forced teardown preempts the staged change");
    check(!f.service.can_execute(delayed.front()), "the delayed write cannot run after teardown starts");
    auto removal = f.step();
    check(removal.size() == 1 && removal.front().operation == Operation::Remove && removal.front().before.local[1] == 5,
          "teardown removes the confirmed component");
    // The engine applies the delayed write after removal was planned: the removal no longer matches and is replanned.
    body.bytes = delayed.front().after;
    check(!f.service.can_execute(removal.front()), "a removal never deletes bytes it did not observe");
    removal = f.step();
    check(removal.size() == 1 && removal.front().operation == Operation::Remove && removal.front().before.local[1] == 6,
          "teardown replans against the late-applied bytes");
    f.apply(removal);
    f.step();
    check(body.root == Component::Absent && f.service.query(12, h).state == KILN_ATTACH_ENDED,
          "teardown leaves no relation for a later peer to receive");
    check(!f.service.can_execute(delayed.front()) && !f.service.can_execute(removal.front()),
          "no command of the ended relation can run again");
    check(f.service.update(12, h, {{0, 7, 0}, {0, 0, 0, 1}}).reason == KILN_ATTACH_STALE, "an ended handle cannot update");

    // Generation-aware: commands for an old child incarnation never apply to a new body with the same numeric ID.
    const auto next = f.attach(f.a, f.b);
    check(f.service.update(12, next, {{0, 8, 0}, {0, 0, 0, 1}}).state == KILN_ATTACH_PENDING, "new relation staged");
    const auto old_generation = f.step();
    check(old_generation.size() == 1, "write for the first incarnation scheduled");
    f.game.entities[f.b.entity].first.generation = 2;
    check(!f.service.can_execute(old_generation.front()), "a write for an old child generation cannot run");
    const Key reborn{f.b.entity, 2, f.game.session, 0};
    // The reborn body still holds byte-identical root bytes: only the generation tells the two bodies apart.
    const Root reborn_bytes = f.game.entities[f.b.entity].second.bytes;
    check(f.game.entities[f.b.entity].second.root == Component::Present, "the reborn body starts with matching bytes");
    check(f.step().empty(), "the old incarnation plans no write or removal on the reborn body");
    f.step();
    check(f.service.query(12, next).state == KILN_ATTACH_ENDED && f.service.query(12, next).reason == KILN_ATTACH_CHILD_GONE,
          "the old incarnation's relation ends without touching the new body");
    check(f.game.entities[f.b.entity].second.root == Component::Present &&
          f.game.entities[f.b.entity].second.bytes == reborn_bytes, "the reborn body's component is left as it was");
    f.game.entities[f.b.entity].second.root = Component::Absent;
    const auto fresh = f.attach(f.a, reborn);
    check(f.service.query(12, fresh).state == KILN_ATTACH_ACTIVE && f.service.query(12, next).state == KILN_ATTACH_ENDED,
          "a fresh relation for the new incarnation is independent of the old receipt");
}

// The live program writes synchronously, so a staged change is already visible when a forced end arrives between the
// program and the next Pre (the ride seat's forced detach). Teardown keeps the rider guard's forced exit, publishes no
// update and removes the bytes the write left.
void forced_end_after_a_visible_write_keeps_the_guard_exit() {
    Fixture f;
    Watch w(f);
    FakeGame::current = &f.game;
    const auto player = f.game.spawn(16, true);
    const auto h = f.attach(f.a, player);
    check(f.service.update(12, h, {{0, 2, 0}, {0, 0, 0, 1}}).state == KILN_ATTACH_PENDING, "guarded offset change staged");
    const auto write = f.step();
    check(write.size() == 1 && write.front().operation == Operation::Write, "guarded write scheduled");
    f.apply(write);
    check(f.service.force_end(12, h).state == KILN_ATTACH_ENDING, "a forced end arrives before the next Pre");
    check(f.game.preparing == 1 && f.game.final_reason == KILN_ATTACH_FORCED, "the guard prepares a forced exit");
    const auto seen = w.notices.size();
    const auto removal = f.step();
    for (size_t i = seen; i < w.notices.size(); ++i)
        check(w.notices[i].first != KILN_ATTACH_UPDATED, "a forced end never publishes the written change");
    check(f.service.query(12, h).state == KILN_ATTACH_ENDING, "the relation stays in teardown");
    check(removal.size() == 1 && removal.front().operation == Operation::Remove && removal.front().before.local[1] == 2,
          "teardown removes the bytes the write left");
    f.apply(removal);
    f.step();
    const auto ended = f.service.query(12, h);
    check(f.game.entities[player.entity].second.root == Component::Absent && ended.state == KILN_ATTACH_ENDED &&
          ended.reason == KILN_ATTACH_FORCED, "the rider is detached and the relation ends as forced");
    check(f.game.preparing == 1 && f.game.completed == 1 && f.game.final_reason == KILN_ATTACH_FORCED,
          "the guard completes the forced exit once");
    check(w.notices.back() == std::pair<uint32_t, KilnHandle>{KILN_ATTACH_FINAL_END, h}, "one final end closes the relation");
    FakeGame::current = nullptr;
}
}  // namespace

void point_lifecycle() {
    Fixture f;
    auto request = root(f.a, f.b);
    request.target = KILN_ATTACH_TARGET_POINT;
    request.flags = 0;
    request.point = 5;
    check(f.service.attach(12, request).reason == KILN_ATTACH_POINT_UNAVAILABLE, "uninitialized point refuses without root fallback");
    f.game.slots[f.a.entity] = 1u << request.point;
    const auto proposed = f.service.attach(12, request);
    check(proposed.state == KILN_ATTACH_PENDING, "qualified point is admitted and stays pending");
    KilnAttachmentPointObservation observed{};
    check(!f.service.observed_point(f.b.entity, observed), "pending write is not observed");
    f.apply(f.step());
    f.step();
    check(f.service.observed_point(f.b.entity, observed) && observed.slot == request.point &&
          observed.revision == 1 && observed.offset.position[1] == 1, "confirmed point transports first revision");
    check(f.service.attach(12, root(f.c, f.b)).reason == KILN_ATTACH_ENGINE_CONFLICT,
          "changing engine component kinds requires an explicit end");
    check(f.service.update(12, proposed.handle, {{0, 3, 0}, {0, 0, 0, 1}}).state == KILN_ATTACH_PENDING,
          "point offset update accepted");
    check(f.service.observed_point(f.b.entity, observed) && observed.revision == 1,
          "pending offset does not replace confirmed revision");
    f.apply(f.step());
    f.step();
    check(f.service.observed_point(f.b.entity, observed) && observed.revision == 2 &&
          observed.offset.position[1] == 3, "offset update increments confirmed revision");
    auto move = request;
    move.parent = f.c;
    f.game.slots[f.c.entity] = f.game.slots[f.a.entity];
    const auto replacement = f.service.attach(12, move);
    check(replacement.state == KILN_ATTACH_PENDING, "same-kind replacement accepted");
    f.apply(f.step());
    f.step();
    check(f.service.observed_point(f.b.entity, observed) && observed.handle == replacement.handle &&
          observed.revision == 1 && observed.parent.entity == f.c.entity, "replacement has its own revision series");
    check(f.service.end(12, proposed.handle).reason == KILN_ATTACH_STALE,
          "delayed end cannot detach replacement point");
    f.game.slots[f.c.entity] = 0;
    check(!f.service.observed_point(f.b.entity, observed), "lost slot cannot be advertised");
    f.apply(f.step());
    f.step();
    check(f.service.query(12, replacement.handle).reason == KILN_ATTACH_CAPABILITY_LOST,
          "loss of initialized slot retires relation");
    const auto player = f.game.spawn(10, true);
    request.child = player;
    f.game.qualified_rider = {};
    FakeGame::current = &f.game;
    check(f.service.attach(12, request).reason == KILN_ATTACH_GUARD_UNAVAILABLE && !f.game.begun,
          "player point remains closed even if the root guard exists");
    f.game.qualified_rider = player;
    const auto ride = f.service.attach(12, request);
    check(ride.state == KILN_ATTACH_PENDING && f.game.begun == 1, "an exact qualified rider needs a guard on the point");
    auto work = f.step();
    check(work.size() == 1 && work.front().point && work.front().player, "slot write carries player protection");
    f.game.guard_valid = false;
    check(!f.service.can_execute(work.front()), "lost point protection blocks worker writes");
    f.game.guard_valid = true;
    f.apply(work);
    f.step();
    check(f.service.observed_point(player.entity, observed) && observed.handle == ride.handle,
          "only a confirmed and guarded rider can publish its slot");
    check(f.service.update(12, ride.handle, {{0, 2, 0}, {0, 0, 0, 1}}).state == KILN_ATTACH_PENDING,
          "the guard can authorize a live point offset change");
    f.apply(f.step());
    f.step();
    check(f.service.observed_point(player.entity, observed) && observed.revision == 2 && observed.offset.position[1] == 2,
          "a guarded offset publishes exactly once on confirmation");
    f.game.qualified_rider.player_session++;
    check(!f.service.observed_point(player.entity, observed), "loss of qualification ends observation immediately");
    f.apply(f.step());
    f.step();
    check(f.service.query(12, ride.handle).reason == KILN_ATTACH_CAPABILITY_LOST &&
          f.game.preparing == 1 && f.game.completed == 1, "point loss follows mandatory rider recovery exactly once");
    check(f.game.entities[player.entity].second.point == Component::Absent, "the guarded point is removed");
    FakeGame::current = nullptr;
}

void synthetic_binding() {
    for (bool point : {false, true}) {
        Fixture f;
        const auto rider = f.game.spawn(10, true);
        FakeGame::current = &f.game;
        auto request = root(f.a, rider);
        if (point) {
            request.target = KILN_ATTACH_TARGET_POINT;
            request.flags = 0;
            request.point = 3;
            f.game.slots[f.a.entity] = 1 << 3;
        }
        f.game.qualified_rider = rider;
        const auto attempt = f.service.attach(12, request);
        const auto work = f.step();
        check(work.size() == 1 && f.service.can_execute(work.front()), "exact bot may board");
        ++f.game.bot_id;
        check(!f.service.can_execute(work.front()), "a replacement bot cannot consume pending work");
        f.step();
        check(f.service.query(12, attempt.handle).state == KILN_ATTACH_ENDED, "replacement before write revokes admission");
        const auto handle = f.service.attach(12, request).handle;
        f.apply(f.step());
        f.step();
        ++f.game.bot_id;
        KilnAttachmentPointObservation observed{};
        check(!f.service.observed_point(rider.entity, observed), "a replacement cannot inherit the confirmed point");
        check(f.service.update(12, handle, request.offset).reason == KILN_ATTACH_GUARD_UNAVAILABLE,
              "offset cannot switch the bot using the same stamp");
        f.apply(f.step());
        f.step();
        check(f.service.query(12, handle).reason == KILN_ATTACH_CAPABILITY_LOST, "lost bot retires the old relation");
        FakeGame::current = nullptr;
    }
}

void lab_session_matching() {
    static KilnLabBotInfo row{};
    static KilnPlayerInputSession live{37, 91, 2, 65, 35, 0};
    row.id = 1;
    row.joined_step = 40; // Lab step and player join step use different clocks.
    row.in_game_step = 50;
    row.entity = live.entity;
    row.phase = KILN_LABBOT_IN_GAME;
    row.slot = live.entity - 1;
    row.machine = live.peer;
    row.player = live.connection;
    Key key{live.entity, 1, live.world_session, kiln::entitystamp::player(live.connection, live.joined_step)};
    KilnLabBotApi bots{};
    bots.header.size = sizeof bots;
    bots.status = [](KilnLabBotStatus* s) -> KilnResult { s->available = 1; return KILN_OK; };
    bots.list = [](KilnLabBotInfo* out, uint32_t, uint32_t* count) -> KilnResult {
        *out = row;
        *count = 1;
        return KILN_OK;
    };
    KilnPlayerStateApi input{};
    input.header.size = sizeof input;
    input.input_session = [](KilnEntity, KilnPlayerInputSession* out) -> KilnResult { *out = live; return KILN_OK; };
    AdmittedRider pinned{};
    check(lab_rider(key, &bots, &input, &pinned), "exact live lab session");
    check(pinned.source == RiderSource::lab && pinned.complete(), "a lab binding names its source");
    check(lab_rider(key, &bots, nullptr, &pinned, true), "worker checks roster without tick-only input");
    ++row.id;
    check(!lab_rider(key, &bots, nullptr, &pinned, true), "worker rejects another bot with the same handles");
    --row.id;
    ++row.joined_step;
    check(!lab_rider(key, &bots, &input, &pinned), "different bot join at the same player stamp");
    --row.joined_step;
    ++row.machine;
    ++live.peer;
    check(!lab_rider(key, &bots, &input, &pinned), "changing bot and roster together cannot transfer the seat");
    --row.machine;
    --live.peer;
    row.id = 0;
    check(!lab_rider(key, &bots, &input), "unassigned lab identity");
    row.id = 1;
    ++row.machine;
    check(!lab_rider(key, &bots, &input), "reused connection with a different peer");
    --row.machine;
    ++row.player;
    check(!lab_rider(key, &bots, &input), "reused slot with a different connection");
    --row.player;
    ++live.joined_step;
    check(!lab_rider(key, &bots, &input), "same bot handle after rejoining");
    --live.joined_step;
    ++key.world;
    check(!lab_rider(key, &bots, &input), "previous world");
    --key.world;
    row.phase = KILN_LABBOT_SPAWNING;
    check(!lab_rider(key, &bots, &input), "bot still spawning");
    row.phase = KILN_LABBOT_IN_GAME;
    input.header.size = offsetof(KilnPlayerStateApi, input_session);
    check(!lab_rider(key, &bots, &input), "old input table refuses");
}

// The player source: the game's own player record for the key's slot (attachment_rider.h).
void player_session_matching() {
    static KilnPlayerInputSession live{37, 91, 2, 65, 0, 0};  // a host's own player: machine 0
    static KilnPlayer record{};
    static KilnResult roster = KILN_OK, input_rc = KILN_OK;
    record = {};
    record.size = sizeof record;
    record.entity = 2;
    record.slot = 1;
    record.state = KILN_PLAYER_IN_GAME;
    record.flags = KILN_PLAYER_FROM_RECORDS;
    record.handle = 65;
    record.joined_step = 91;
    KilnPlayersApi players{};
    players.header = {sizeof players, KILN_PLAYERS_VERSION};
    players.get = [](KilnEntity, KilnPlayer* out) -> KilnResult {
        if (roster == KILN_OK) *out = record;
        return roster;
    };
    KilnPlayerStateApi input{};
    input.header.size = sizeof input;
    input.input_session = [](KilnEntity, KilnPlayerInputSession* out) -> KilnResult {
        if (input_rc == KILN_OK) *out = live;
        return input_rc;
    };
    Key key{2, 1, 37, kiln::entitystamp::player(65, 91)};
    AdmittedRider pinned{};
    check(player_rider(key, &players, &input, &pinned) && pinned.source == RiderSource::player && pinned.complete(),
          "exact live player");
    check(!pinned.id && !pinned.bot_joined && !pinned.in_game && pinned.connection == 65 && pinned.peer == 0 &&
          pinned.joined == 91, "a player binding has no bot fields, and the local machine may be 0");
    check(player_rider(key, &players, &input, &pinned), "the bound player still matches");
    check(player_rider(key, &players, nullptr, &pinned, true), "worker checks the roster without tick-only input");
    bool replaced = false;
    ++live.peer;
    check(!player_rider(key, &players, &input, &pinned, false, &replaced) && replaced,
          "another machine in the slot under the same record is a replacement");
    --live.peer;
    live.connection = 129, live.joined_step = 95, record.handle = 129, record.joined_step = 95;
    check(!player_rider(key, &players, &input, &pinned, false, &replaced) && replaced, "a reconnect is never the admitted session");
    check(!player_rider(key, &players, nullptr, &pinned, true, &replaced) && replaced, "the worker sees the reconnect in the roster");
    AdmittedRider fresh{};
    check(!player_rider(key, &players, &input, &fresh) && !fresh.bound(), "the new session does not match the old key");
    live.connection = 65, live.joined_step = 91, record.handle = 65, record.joined_step = 91;
    input_rc = KILN_ERR_NOT_FOUND;
    check(!player_rider(key, &players, &input, &pinned, false, &replaced) && replaced, "a player who left is gone");
    input_rc = KILN_ERR_UNAVAILABLE;
    check(!player_rider(key, &players, &input, &pinned, false, &replaced) && !replaced, "an input outage is not a disconnect");
    input_rc = KILN_OK;
    roster = KILN_ERR_UNAVAILABLE;
    check(!player_rider(key, &players, &input, &pinned, false, &replaced) && !replaced, "a roster outage is not a disconnect");
    check(!player_rider(key, &players, nullptr, &pinned, true, &replaced) && !replaced, "the worker refuses a roster outage");
    roster = KILN_ERR_NOT_FOUND;
    check(!player_rider(key, &players, &input, &pinned, false, &replaced) && replaced, "the roster no longer lists the player");
    roster = KILN_OK;
    record.state = KILN_PLAYER_LEAVING;
    check(!player_rider(key, &players, &input, &pinned, false, &replaced) && replaced, "a leaving player is not in game");
    check(!player_rider(key, &players, nullptr, &pinned, true), "the worker refuses a leaving player");
    record.state = KILN_PLAYER_IN_GAME;
    record.flags = 0;
    check(!player_rider(key, &players, &input, &pinned), "a log-only roster entry is not the record");
    record.flags = KILN_PLAYER_FROM_RECORDS;
    ++key.world;
    check(!player_rider(key, &players, &input, &pinned), "previous world");
    --key.world;
    ++key.generation;  // the ECS generation is checked by the body (inspect), not the player source
    check(player_rider(key, &players, &input, &pinned), "the player source does not judge the body generation");
    --key.generation;
    live.connection = 66;  // slot bits say slot 2
    check(!player_rider(key, &players, &input, &pinned), "the connection must name the key's slot");
    live.connection = 65;
    key.player_session ^= 1;
    check(!player_rider(key, &players, &input, &pinned, false, &replaced) && replaced, "another join's stamp");
    key.player_session ^= 1;
    AdmittedRider unbound{};
    check(!player_rider(key, &players, nullptr, &unbound, true) && !unbound.bound(), "a worker never admits");
    AdmittedRider lab{1, 65, 7, 91, 1, 2, RiderSource::lab};
    check(!player_rider(key, &players, &input, &lab), "a lab binding is never checked as a player");
    auto half = pinned;
    half.id = 3;
    check(!player_rider(key, &players, nullptr, &half, true), "a player binding with a bot ID is incomplete");
    check(!player_rider(key, nullptr, &input, &pinned), "no roster, no rider");
    input.header.size = offsetof(KilnPlayerStateApi, input_session);
    check(!player_rider(key, &players, &input), "old input table refuses");
}

// Admission picks one source; a bound rider is checked only by its own source.
void admission_sources() {
    static KilnLabBotInfo row{};
    static KilnResult list_rc = KILN_OK;
    static uint32_t rows = 1;
    static KilnPlayerInputSession live{37, 91, 2, 65, 35, 0};
    static KilnPlayer record{};
    row = {};
    row.size = sizeof row;
    row.id = 4, row.joined_step = 40, row.in_game_step = 50, row.entity = 2, row.slot = 1;
    row.phase = KILN_LABBOT_IN_GAME, row.machine = 35, row.player = 65;
    record = {};
    record.size = sizeof record;
    record.entity = 2, record.slot = 1, record.state = KILN_PLAYER_IN_GAME, record.flags = KILN_PLAYER_FROM_RECORDS;
    record.handle = 65, record.joined_step = 91;
    KilnLabBotApi bots{};
    bots.header.size = sizeof bots;
    bots.status = [](KilnLabBotStatus* s) -> KilnResult { s->available = 1; return KILN_OK; };
    bots.list = [](KilnLabBotInfo* out, uint32_t, uint32_t* count) -> KilnResult {
        if (list_rc != KILN_OK) return list_rc;
        if (rows) *out = row;
        *count = rows;
        return KILN_OK;
    };
    KilnPlayersApi players{};
    players.header = {sizeof players, KILN_PLAYERS_VERSION};
    players.get = [](KilnEntity, KilnPlayer* out) -> KilnResult { *out = record; return KILN_OK; };
    KilnPlayerStateApi input{};
    input.header.size = sizeof input;
    input.input_session = [](KilnEntity, KilnPlayerInputSession* out) -> KilnResult { *out = live; return KILN_OK; };
    const Key key{2, 1, 37, kiln::entitystamp::player(65, 91)};
    const RiderAdmission none{}, players_only{false, true}, lab_only{true, false}, both{true, true};
    AdmittedRider r{};
    check(!admitted_rider(key, none, &bots, &players, &input, &r) && !r.bound(), "no open source admits nobody");
    check(!admitted_rider(key, both, &bots, &players, &input, nullptr), "admission needs somewhere to bind");
    // A marked lab's exact bot is a lab rider, even with player carry on.
    check(admitted_rider(key, both, &bots, &players, &input, &r) && r.source == RiderSource::lab && r.id == 4,
          "a listed bot on an open lab binds the lab source");
    r = {};
    check(admitted_rider(key, lab_only, &bots, &players, &input, &r) && r.source == RiderSource::lab, "lab only: the bot");
    // A lab bot without the marker is a player like any other (how a lab proves the player path).
    r = {};
    check(admitted_rider(key, players_only, &bots, &players, &input, &r) && r.source == RiderSource::player && !r.id,
          "without the lab source the bot's player record admits it as a player");
    // A real player on a marked lab: the complete roster has no bot in the slot.
    rows = 0;
    r = {};
    check(admitted_rider(key, both, &bots, &players, &input, &r) && r.source == RiderSource::player,
          "a real player on an open lab is a player rider");
    r = {};
    check(!admitted_rider(key, lab_only, &bots, &players, &input, &r) && !r.bound(),
          "with player carry off a real player is refused on a lab");
    rows = 1;
    // A live bot that is not the exact lab rider (still spawning) is never admitted as a player instead.
    row.phase = KILN_LABBOT_SPAWNING;
    r = {};
    check(!admitted_rider(key, both, &bots, &players, &input, &r) && !r.bound(), "a spawning bot stays on the lab path");
    // A bot that left keeps its row; it no longer holds the slot.
    row.phase = KILN_LABBOT_LEFT;
    check(admitted_rider(key, both, &bots, &players, &input, &r) && r.source == RiderSource::player,
          "a slot a bot left is a player's");
    row.phase = KILN_LABBOT_IN_GAME;
    // A bot roster outage refuses: it never falls through to the player source.
    list_rc = KILN_ERR_UNAVAILABLE;
    AdmittedRider o{};
    check(!admitted_rider(key, both, &bots, &players, &input, &o) && !o.bound(), "a roster outage refuses admission");
    check(admitted_rider(key, both, &bots, &players, &input, &r), "a bound player ignores the bot roster");
    list_rc = KILN_OK;
    // Bound riders: each checked only by its own source, open sources ignored.
    AdmittedRider lab{};
    check(admitted_rider(key, lab_only, &bots, &players, &input, &lab) && lab.source == RiderSource::lab, "bind a bot");
    check(admitted_rider(key, none, &bots, &players, &input, &lab), "a bound bot needs no open source");
    check(admitted_rider(key, none, &bots, &players, nullptr, &lab, true), "the worker checks the bound bot");
    ++row.id;
    bool replaced = false;
    check(!admitted_rider(key, none, &bots, &players, &input, &lab, false, &replaced) && replaced,
          "another bot under the same handles replaces the lab rider");
    check(admitted_rider(key, none, &bots, &players, &input, &r) && r.source == RiderSource::player,
          "the same swap does not touch a player rider");
    --row.id;
    check(admitted_rider(key, none, &bots, &players, nullptr, &r, true), "the worker checks the bound player");
    ++live.peer;
    check(!admitted_rider(key, none, &bots, &players, &input, &r, false, &replaced) && replaced,
          "the player's machine changed: replaced");
    --live.peer;
    AdmittedRider unbound{};
    check(!admitted_rider(key, both, &bots, &players, nullptr, &unbound, true) && !unbound.bound(), "workers never admit");
    AdmittedRider broken{0, 65, 35, 91, 0, 0, RiderSource::lab};
    check(!admitted_rider(key, both, &bots, &players, &input, &broken), "an incomplete lab binding is refused");
}

int main() {
    synthetic_binding();
    lab_session_matching();
    player_session_matching();
    admission_sources();
    point_lifecycle();
    graph_and_changes();
    validation_and_retirement();
    concurrent_cancellation();
    cancel_replacement();
    stale_work_and_unknown_bytes();
    guarded_child();
    guarded_losses();
    classification_drift();
    guard_must_survive_to_write_and_confirmation();
    world_stop_delivers_final_notices_without_another_step();
    unreadable_child_keeps_protected_teardown_pending(true);
    unreadable_child_keeps_protected_teardown_pending(false);
    unload_and_loss();
    forced_end_is_owner_bound_and_non_vetoable();
    exact_receipt_can_expire_after_verified_teardown();
    root_relation_replication_state();
    forced_end_after_a_visible_write_keeps_the_guard_exit();
    chosen_exits();
    seated_riders();
    teleported_riders();
    seat_heights();
    {
        // W12: far finite offsets (< 2^31 fixed-point world width) succeed and warn once; >= 2^31 / NaN still refused.
        Fixture f;
        Request far = root(f.a, f.b);
        far.offset.position[0] = 2000000.0f;
        check(f.service.attach(12, far).state == KILN_ATTACH_PENDING, "offset 2e6 m is accepted (W12)");
        check(f.game.warnings.size() == 1, "far offset warns once (W12)");
        Request too_wide = root(f.a, f.c);
        too_wide.offset.position[0] = 2147483648.0f;
        check(f.service.attach(12, too_wide).reason == KILN_ATTACH_INVALID, "offset at 2^31 m fixed-point width is refused");

        // W14: more than 1024 active links and more than 256 watches are accepted (growing maps) and warn once each.
        Fixture big;
        std::vector<KilnHandle> handles;
        for (uint32_t i = 0; i < 1030; ++i) {
            const Key child = big.game.spawn(5000 + i);
            const auto st = big.service.attach(12, root(big.a, child));
            check(st.state == KILN_ATTACH_PENDING, "link beyond 1024 is accepted (W14)");
            handles.push_back(st.handle);
        }
        check(big.service.query(12, handles.back()).state == KILN_ATTACH_PENDING, "lookup past 1024 links works");
        for (int i = 0; i < 260; ++i) {
            const auto wh = big.service.watch(12, [](uint32_t, const State*, void*) -> bool { return true; }, nullptr);
            check(wh != 0, "watch beyond 256 is accepted (W14)");
        }
        check(big.game.warnings.size() == 2, "W14 warns once for >1024 links and once for >256 watches");
    }
    std::cout << checks << " attachment lifecycle checks passed\n";
}
