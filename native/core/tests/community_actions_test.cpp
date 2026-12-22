// SPDX-License-Identifier: MIT
// Controlled action fixtures only. The private loader issues a separate checked
// permission for each binding, even when both aliases refer to the same action.
#include "services/community_site.h"
#include "services/hooks_timing.h"
#include "latch_wait.h"
#include <algorithm>
#include <array>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <latch>
#include <stdexcept>
#include <thread>

namespace {
using Site = kiln::gate::CommunitySite;
using Code = Site::Status;
unsigned checks{};
void expect(bool ok, const char* reason) {
    if (!ok) { std::fprintf(stderr, "Community action check failed: %s\n", reason); std::abort(); }
    ++checks;
}

struct Right {
    std::atomic<unsigned> entered{}, left{}, releases{};
    std::atomic<bool> held{};
    KilnHandle token = 0;
    Site::Lease lease() {
        return {
            this,
            [](void* context) noexcept {
                auto& me = *static_cast<Right*>(context);
                if (me.held) return false;
                ++me.entered;
                return true;
            },
            [](void* context) noexcept { ++static_cast<Right*>(context)->left; },
            [](void* context) noexcept {
                auto& me = *static_cast<Right*>(context);
                if (me.entered != me.left || ++me.releases != 1) std::abort();
            },
        };
    }
    void stage(Site& site, KilnOwner owner) {
        token = site.stage_call(owner, lease());
        expect(token && !site.ready(owner, token), "a new right is pending");
    }
};

struct Block {
    std::latch in{1}, resume{1};
    static void pause(void* ctx) {
        auto& block = *static_cast<Block*>(ctx);
        block.in.count_down();
        wait_seen(block.resume);
    }
};

struct Host {
    struct Accounts {
        kiln::hooks::timing::Counter normal, caller, broken, tap;
        unsigned lookups = 0;
        static kiln::hooks::timing::Counter* find(void* ctx, std::string_view owner, std::string_view label) noexcept {
            auto& a = *static_cast<Host*>(ctx)->accounts;
            ++a.lookups;
            if (label == "fixture.action#amount" && owner == "owner:6") return &a.tap;
            if (label == "fixture.action#amount" && owner == "owner:7") return &a.broken;
            expect(label == "fixture.action", "use the existing function account label");
            if (owner == "owner:6") return &a.normal;
            if (owner == "owner:4") return &a.caller;
            if (owner == "owner:7") return &a.broken;
            std::abort();
        }
    };
    Accounts* accounts;
    unsigned original{}, notifications{}, faults{};
    Block* block = nullptr;
    bool unwind = false;
    bool report_failure = false;
    KilnHandle recursive = 0;
    Code nested = Code::Ok;
    static uint32_t action(void* ctx, Site::Input args) {
        auto& me = *static_cast<Host*>(ctx);
        ++me.original;
        if (me.recursive) me.nested = me.site.call(2, me.recursive, args).status;
        if (me.block) Block::pause(me.block);
        if (me.unwind) throw args.item;
        return args.item + args.amount;
    }
    static void fault(void* ctx, KilnOwner, unsigned) {
        auto& me = *static_cast<Host*>(ctx);
        ++me.faults;
        if (me.report_failure) throw std::runtime_error("reporting offline");
    }
    explicit Host(uint32_t modes = KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE, Accounts* totals = nullptr)
        : accounts(totals), site(this, action, fault, modes, totals ? Accounts::find : nullptr) {}
    Site site;
};

void direct(bool reverse, bool fallback) {
    Right a, b, bad;
    Host host;
    auto& site = host.site;
    constexpr Site::Input in{12, 7};
    Site old(nullptr, [](void*, uint32_t) {}, nullptr);
    expect(!old.stage_call(1, bad.lease()) && old.call(1, 1, in).status == Code::Unsupported, "no call through observe");
    expect(!site.stage_call(0, bad.lease()) && !site.stage_call(1, {}) && !bad.releases, "failed admission retains ownership");
    (reverse ? b : a).stage(site, reverse ? 2 : 1);
    (reverse ? a : b).stage(site, reverse ? 1 : 2);
    expect(site.call(1, a.token, in).status == Code::Closed, "no permission before publication");
    auto watch = site.stage(3, 0, {&host, [](void* c, uint32_t value) -> int32_t {
        auto& me = *static_cast<Host*>(c);
        ++me.notifications;
        return value == 12;
    }, nullptr, nullptr});
    auto generation = site.publish();
    expect(watch && site.ready(1, a.token) && site.ready(2, b.token), "independent readiness");
    expect(site.call(2, a.token, in).status == Code::Closed && !site.close(2, a.token), "wrong caller");
    expect(site.call(3, watch, in).status == Code::Closed, "an observer is not a call right");
    expect(site.call(1, a.token, {12, 1000001}).status == Code::Invalid, "later argument validation");
    a.held = true;
    expect(site.call(1, a.token, in).status == Code::Denied && !a.entered, "held proof");
    a.held = false;
    Code from_worker{};
    std::thread worker([&] { from_worker = site.call(1, a.token, in).status; });
    worker.join();
    expect(from_worker == Code::WrongThread && !host.original, "tick affinity");
    host.recursive = b.token;
    auto first = site.call(1, a.token, in, fallback);
    expect(first.status == Code::Ok && first.generation == generation && first.value == 19, "captured result");
    expect(host.nested == Code::Recursive && host.original == 1 && host.notifications == 1, "no recursion through alias");
    expect(a.entered == 1 && a.left == 1 && site.close(1, a.token), "one lease");
    site.publish();
    expect(a.releases == 1 && site.call(1, a.token, in).status == Code::Closed, "closed right");
    host.unwind = true;
    try { (void)site.call(2, b.token, in, fallback); expect(false, "must preserve action unwind"); }
    catch (uint32_t item) { expect(item == in.item, "original exception"); }
    host.unwind = false;
    expect(b.left == 1 && host.notifications == 1 && !host.faults, "unwind balances leases and skips observers");
    expect(site.call(2, b.token, in, fallback).value == 19 && host.original == 3 && host.notifications == 2, "other alias intact");
}

void no_handlers(bool pin, bool timed) {
    Right grant, other;
    Host::Accounts accounts;
    Host host(KILN_GF_MODE_CALL, timed ? &accounts : nullptr);
    auto& site = host.site;
    grant.stage(site, 1);
    other.stage(site, 2);
    const auto published = site.publish();
    constexpr Site::Input input{111, 7};
    grant.held = true;
    expect(site.call(1, grant.token, input, pin).status == Code::Denied && !host.original &&
           !grant.entered && !grant.left, "empty action still checks the caller lease");
    grant.held = false;
    host.recursive = other.token;
    host.unwind = true;
    try {
        (void)site.call(1, grant.token, input, pin);
        expect(false, "empty action must propagate an unwind");
    } catch (uint32_t item) {
        expect(item == input.item, "empty action preserves the original failure");
    }
    expect(host.original == 1 && host.nested == Code::Recursive && !other.entered &&
           grant.entered == 1 && grant.left == 1, "empty action balances its lease and rejects recursion on unwind");
    host.unwind = false;
    auto result = site.call(1, grant.token, input, pin);
    expect(result.status == Code::Ok && result.value == 118 && result.generation == published &&
           host.original == 2 && grant.entered == 2 && grant.left == 2, "the next action has a fresh invocation");
    expect(site.close(1, grant.token) && site.call(1, grant.token, input, pin).status == Code::Closed &&
           host.original == 2, "empty action never reuses a revoked lease");
}

void retire(bool captured_only, bool fallback) {
    Right old, current;
    Host host;
    auto& site = host.site;
    old.stage(site, 1);
    site.publish();
    Block block;
    if (!captured_only) host.block = &block;
    bool retired{};
    std::thread replace([&] {
        wait_seen(block.in);
        retired = site.close(1, old.token);
        current.token = site.stage_call(1, current.lease());
        site.publish();
        if (old.releases) std::abort();
        block.resume.count_down();
    });
    auto result = site.call(1, old.token, {12, 7}, fallback, &block, captured_only ? Block::pause : nullptr);
    replace.join();
    host.block = nullptr;
    expect(retired && current.token && old.token != current.token, "replace binding");
    expect(result.status == (captured_only ? Code::Closed : Code::Interrupted) && !result.value, "no stale success");
    expect(host.original == unsigned(!captured_only) && old.entered == host.original && !current.entered, "no successor admission");
    expect(old.left == old.entered && old.releases == 1, "last release follows final exit");
    expect(site.call(1, old.token, {12, 7}).status == Code::Closed, "old right remains stale");
    expect(site.call(1, current.token, {12, 7}).status == Code::Ok && current.entered == 1, "replacement callable");
}

struct Phase {
    enum Role { Add, Corrupt, Throw, RejectProposal, Deny, Observe, After, Pass } role;
    uint32_t index;
    unsigned* serial;
    bool held{};
    bool disabled{};
    unsigned entries{}, exits{}, order{};
    Site::Outcome final{};
    Site::Lease lease() {
        return {this, [](void* c) noexcept {
            auto& p = *static_cast<Phase*>(c);
            if (p.held) return false;
            ++p.entries;
            return true;
        }, [](void* c) noexcept { ++static_cast<Phase*>(c)->exits; }, nullptr};
    }
    static int32_t before(void* c, Site::Edit* change) {
        auto& p = *static_cast<Phase*>(c);
        p.order = ++*p.serial;
        p.final.input = change->input;
        switch (p.role) {
            case Add: change->input.amount += p.index; break;
            case Corrupt: change->input.item = 999; change->input.amount = 0; break;
            case Throw: change->input.item = 998; throw 123;
            case RejectProposal:
                *change = {{997, 1}, 1, 55};
                return 0;
            case Deny: change->cancel = 1; change->value = p.index; break;
            default: break;
        }
        return 1;
    }
    static int32_t finish(void* c, const Site::Outcome* snapshot) {
        auto& p = *static_cast<Phase*>(c);
        p.order = ++*p.serial;
        p.final = *snapshot;
        return 1;
    }
    KilnHandle attach(Site& site, KilnOwner owner, int priority, uint32_t extra = 0) {
        auto disable = [](void* c) { static_cast<Phase*>(c)->disabled = true; };
        if (role == Observe || role == After)
            return site.stage_handler(owner, priority, {lease(), disable, nullptr, finish,
                role == Observe ? KILN_GF_MODE_OBSERVE : KILN_GF_MODE_AFTER});
        return site.stage_handler(owner, priority, {lease(), disable, before, nullptr, KILN_GF_MODE_BEFORE | extra});
    }
};
constexpr uint32_t editing = KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE | KILN_GF_MODE_BEFORE |
    KILN_GF_MODE_AFTER | Site::edit_arguments | KILN_GF_MODE_CANCEL;

void transactional_edits(Phase::Role failure, bool pin) {
    unsigned serial = 0;
    Phase first{Phase::Add, 3, &serial}, bad{failure, 0, &serial},
          sibling{Phase::Add, 100, &serial}, last{Phase::Add, 2, &serial}, observed{Phase::Observe, 0, &serial};
    Right caller, faulted;
    Host host(editing);
    auto& site = host.site;
    caller.stage(site, 1);
    faulted.stage(site, 3);
    const uint32_t rights = Site::edit_arguments | (failure == Phase::RejectProposal ? KILN_GF_MODE_CANCEL : 0u);
    expect(last.attach(site, 4, -1, Site::edit_arguments) && sibling.attach(site, 3, 0, Site::edit_arguments) &&
           bad.attach(site, 3, 1, rights) && first.attach(site, 2, 2, Site::edit_arguments) &&
           observed.attach(site, 5, 0), "staged modifiers");
    site.publish();
    auto result = site.call(1, caller.token, {12, 7}, pin);
    expect(result.status == Code::Ok && result.value == 24 && host.original == 1, "single action with both good edits");
    expect(bad.final.input.amount == 10 && last.final.input.amount == 10 && last.final.input.item == 12, "atomic rollback");
    expect(observed.final.value == 24 && observed.final.input.amount == 12 && observed.order == 4, "final observation");
    expect(host.faults == 1 && bad.disabled && sibling.disabled && !sibling.entries && bad.entries == bad.exits,
           "one owner fault across aliases");
    expect(!site.ready(3, faulted.token) && site.call(3, faulted.token, {12, 7}).status == Code::Closed, "direct right also closed");
    expect(site.call(1, caller.token, {12, 7}, pin).value == 24 && bad.entries == 1 && host.faults == 1, "no replay");
    first.held = true;
    expect(site.call(1, caller.token, {12, 7}, pin).value == 21 && first.entries == 2, "recheck proof at use");
}

void cancellation(bool cancel) {
    unsigned serial = 0;
    Phase first{Phase::Pass, 0, &serial}, vote{cancel ? Phase::Deny : Phase::Pass, 55, &serial},
          last{Phase::Pass, 0, &serial}, outer{Phase::After, 0, &serial}, inner{Phase::After, 0, &serial},
          unreached{Phase::After, 0, &serial}, observed{Phase::Observe, 0, &serial};
    Right caller;
    Host host(editing);
    auto& site = host.site;
    caller.stage(site, 7);
    expect(first.attach(site, 1, 11) && vote.attach(site, 2, 10, KILN_GF_MODE_CANCEL) && last.attach(site, 3, 9) &&
           outer.attach(site, 1, 11) && inner.attach(site, 2, 10) && unreached.attach(site, 3, 9) &&
           observed.attach(site, 4, 0), "ordered cancellation chain");
    site.publish();
    auto result = site.call(7, caller.token, {12, 7});
    expect(first.order == 1 && vote.order == 2 && unsigned(!cancel) == last.entries, "descending entry");
    expect(host.original == unsigned(!cancel) && result.value == (cancel ? 55u : 19u), "action count and final result");
    expect((result.status == Code::Cancelled) == cancel && inner.order < outer.order && outer.order < observed.order,
           "after in reverse then observe");
    expect(unreached.entries == unsigned(!cancel) && inner.entries == 1 && outer.entries == 1, "legacy owner reachability");
    expect(observed.entries == 1 && observed.final.value == result.value &&
           bool(observed.final.flags & KILN_GF_CALL_CANCELLED) == cancel, "copied outcome");
}

void after_only(bool pin, bool timed) {
    Right caller;
    unsigned serial = 0;
    Phase outer{Phase::After, 0, &serial}, inner{Phase::After, 0, &serial};
    Host::Accounts totals;
    Host host(KILN_GF_MODE_CALL | KILN_GF_MODE_AFTER, timed ? &totals : nullptr);
    caller.stage(host.site, 1);
    expect(outer.attach(host.site, 6, 10) && inner.attach(host.site, 6, 5) && host.site.publish(),
           "stage standalone after handlers");
    host.unwind = true;
    try {
        (void)host.site.call(1, caller.token, {12, 7}, pin);
        expect(false, "after-only original unwind must escape");
    } catch (uint32_t item) {
        expect(item == 12 && inner.order == 1 && outer.order == 2 && !inner.final.value && !outer.final.value &&
               (inner.final.flags & KILN_GF_CALL_UNWINDING) && (outer.final.flags & KILN_GF_CALL_UNWINDING),
               "standalone handlers see the unwind once in reverse order");
    }
    host.unwind = false;
    const auto result = host.site.call(1, caller.token, {12, 7}, pin);
    expect(result.status == Code::Ok && result.value == 19 && host.original == 2 &&
           inner.order == 3 && outer.order == 4 && inner.final.value == 19 && outer.final.value == 19 &&
           !inner.final.flags && !outer.final.flags, "after-only recovery gets the fresh result");
    expect(inner.entries == 2 && outer.entries == 2 && inner.exits == 2 && outer.exits == 2 &&
           totals.normal.read().calls == (timed ? 4u : 0u), "standalone after accounting and admission balance");
}

void explicit_permissions() {
    unsigned serial = 0;
    Right caller;
    Phase invalid{Phase::Add, 3, &serial}, denied{Phase::Deny, 20, &serial};
    Host host(KILN_GF_MODE_CALL | KILN_GF_MODE_BEFORE);
    auto& site = host.site;
    caller.stage(site, 1);
    expect(!invalid.attach(site, 2, 0, Site::edit_arguments) && !denied.attach(site, 3, 0, KILN_GF_MODE_CANCEL), "rights subset");
    expect(invalid.attach(site, 2, 0) && denied.attach(site, 3, 0), "before without edit or cancellation rights");
    site.publish();
    auto result = site.call(1, caller.token, {12, 7});
    expect(result.status == Code::Ok && result.value == 19 && host.original == 1 && host.faults == 2 &&
           invalid.disabled && denied.disabled, "unauthorized change isolated");
    try { Host illegal(KILN_GF_MODE_CANCEL); expect(false, "mode contract"); }
    catch (const std::invalid_argument&) {}
}

void separate_ingress() {
    Right caller;
    Host host(KILN_GF_MODE_CALL | Site::observe_amount);
    auto& site = host.site;
    expect(!site.dispatch(12) && !host.original, "a notification cannot enter an unbound action");
    caller.stage(site, 7);
    struct Visit {
        Site* site;
        Right* caller;
        unsigned calls = 0;
        static int32_t run(void* raw, Site::Input input, uint32_t*) {
            auto& probe = *static_cast<Visit*>(raw);
            ++probe.calls;
            if (probe.calls == 1) {
                expect(probe.site->call(7, probe.caller->token, input).status == Code::Recursive,
                       "tap cannot reenter call");
                expect(probe.site->sample(input).status == Code::Recursive, "tap cannot reenter itself");
            }
            return 1;
        }
    } visit{&site, &caller};
    Site::Lease lease{&visit, [](void*) noexcept { return true; }, [](void*) noexcept {}, nullptr};
    expect(site.stage_tap(8, 0, lease, Visit::run, false, nullptr) != 0, "tap admitted");
    site.publish();
    Code worker{};
    std::thread wrong([&] { worker = site.sample({12, 7}).status; });
    wrong.join();
    expect(worker == Code::WrongThread && !visit.calls, "tap requires its declared tick");
    expect(site.sample({12, 7}).status == Code::Ok && visit.calls == 1 && !host.original, "fresh tap");
    expect(site.call(7, caller.token, {12, 7}).value == 19 && host.original == 1, "fresh call outside tap");
}

struct Replacement {
    enum Mode { Constant, Use, FailBefore, FailAfter, Swallow } mode;
    Host& host;
    KilnOwner owner;
    bool held{}, disabled{};
    unsigned entered{}, left{};
    KilnHandle previous{};
    Code from_worker{}, from_notification{}, first{}, second{}, foreign{}, stale{};
    unsigned masked_actions{};
    static int32_t run(void* c, Site::Input, KilnHandle token, uint32_t* result) {
        auto& me = *static_cast<Replacement*>(c);
        auto& site = me.host.site;
        *result = 700;
        if (me.previous) me.stale = site.original(me.owner, me.previous).status;
        me.previous = token;
        if (me.mode == Constant) return 1;
        if (me.mode == FailBefore) throw 1;
        // A synchronous observer executing on the right thread, even with
        // the right owner and token, is outside the replacement invocation.
        Site other(c, [](void* context, uint32_t) {
            auto& link = *static_cast<Replacement*>(context);
            if (link.host.site.original(link.owner, link.previous).status == Code::Closed) ++link.masked_actions;
        }, nullptr);
        other.dispatch(1, true); // Empty pinned action must still mask the outer original.
        auto attempt = [](void* context, uint32_t) -> int32_t {
            auto& link = *static_cast<Replacement*>(context);
            link.from_notification = link.host.site.original(link.owner, link.previous).status;
            return 1;
        };
        expect(other.stage(me.owner, 0, {c, attempt, nullptr, nullptr}) && other.publish(),
               "nested notification staging");
        other.dispatch(1);
        std::thread worker([&] { me.from_worker = site.original(me.owner, token).status; });
        worker.join();
        me.foreign = site.original(me.owner + 1, token).status;
        auto original = site.original(me.owner, token);
        me.first = original.status;
        me.second = site.original(me.owner, token).status;
        *result = original.value + 5;
        if (me.mode == FailAfter) throw 2;
        return 1;
    }
    KilnHandle stage(int priority) {
        Site::Lease lease{this, [](void* c) noexcept {
            auto& me = *static_cast<Replacement*>(c);
            if (me.held) return false;
            ++me.entered;
            return true;
        }, [](void* c) noexcept { ++static_cast<Replacement*>(c)->left; }, nullptr};
        auto disable = [](void* c) { static_cast<Replacement*>(c)->disabled = true; };
        return host.site.stage_handler(owner, priority, {lease, disable, nullptr, nullptr, KILN_GF_MODE_OVERRIDE, run});
    }
};

void original_rights(Replacement::Mode mode) {
    unsigned serial = 0;
    Right caller;
    Phase after{Phase::After, 0, &serial}, final{Phase::Observe, 0, &serial};
    Host host(editing | KILN_GF_MODE_OVERRIDE);
    auto& site = host.site;
    Replacement prior{Replacement::Constant, host, 3}, winner{mode, host, 4};
    auto late = [&] { return site.call(1, caller.token, {12, 7}); };
    caller.stage(site, 1);
    expect(after.attach(site, 6, 0) && final.attach(site, 6, 0) && prior.stage(500) && winner.stage(-500),
           "override ownership");
    site.publish();
    auto result = late();
    const bool failure = mode == Replacement::FailBefore || mode == Replacement::FailAfter;
    expect(!prior.entered && winner.entered == 1 && winner.left == 1, "latest eligible registration wins");
    expect(result.value == (failure ? 19u : 24u) && host.original == 1 && after.entries == 1 && final.entries == 1 &&
           final.final.value == result.value, "one original and one result even if replacement failed");
    expect(winner.disabled == failure && host.faults == unsigned(failure), "exact fault owner");
    expect(site.original(4, winner.previous).status == Code::Closed, "expired token");
    if (mode != Replacement::FailBefore) {
        expect(winner.masked_actions == 2 && winner.from_notification == Code::Closed,
               "empty and observed nested actions mask the outer original");
        expect(winner.from_worker == Code::Closed && winner.foreign == Code::Closed && winner.first == Code::Ok &&
               winner.second == Code::Closed, "single-use, thread and owner");
    }
    if (!failure) {
        expect(late().value == 24 && winner.stale == Code::Closed, "same owner cannot reuse a prior invocation");
        winner.held = true;
    }
    auto originals = host.original;
    expect(late().value == 700 && host.original == originals && prior.entered == 1 && prior.entered == prior.left,
           "held or failed latest does not shadow earlier winner");
}

void original_unwind(bool fail) {
    unsigned serial = 0;
    Right caller;
    Phase after{Phase::After, 0, &serial}, final{Phase::Observe, 0, &serial};
    Host host(editing | KILN_GF_MODE_OVERRIDE);
    Replacement winner{fail ? Replacement::FailAfter : Replacement::Swallow, host, 4};
    caller.stage(host.site, 1);
    expect(after.attach(host.site, 2, 0) && final.attach(host.site, 2, 0) && winner.stage(0), "unwind staging");
    host.site.publish();
    host.unwind = true;
    try { host.site.call(1, caller.token, {12, 7}); expect(false, "lost original unwind"); }
    catch (uint32_t item) { expect(item == 12, "original exception outranks replacement result or exception"); }
    expect(winner.first == Code::Interrupted && winner.second == Code::Closed && host.original == 1 &&
           host.faults == unsigned(fail) && winner.disabled == fail, "independent action and override exceptions");
    expect(winner.entered == 1 && winner.left == 1 && !final.entries && after.entries == 1 &&
           (after.final.flags & KILN_GF_CALL_UNWINDING) && after.final.value == 0, "unwind after only");
}

// Exercise several complete issuance blocks on independent tick threads.
// Interleave regular tickets and keep the preceding invocation's raw token.
void original_generations() {
    struct Stream {
        std::array<KilnHandle, 1025 + 3> ids{};
        Site* site = nullptr;
        unsigned count = 3, exits = 0;
        static int32_t replace(void* ctx, Site::Input, KilnHandle token, uint32_t* value) {
            auto& stream = *static_cast<Stream*>(ctx);
            if (stream.count > 3 && stream.site->original(3, stream.ids[stream.count - 1]).status != Code::Closed)
                return 0;
            stream.ids[stream.count++] = token;
            const auto original = stream.site->original(3, token);
            *value = original.value;
            return original.status == Code::Ok && stream.site->original(3, token).status == Code::Closed;
        }
        bool run() {
            Host host(KILN_GF_MODE_CALL | KILN_GF_MODE_OVERRIDE);
            site = &host.site;
            const Site::Lease lease{this, [](void*) noexcept { return true; }, [](void*) noexcept {}, nullptr};
            auto caller = lease;
            caller.exit = [](void* raw) noexcept {
                auto& stream = *static_cast<Stream*>(raw);
                // The caller is still leaving the site but its trace has
                // already expired. This check must not access a dead frame.
                if (stream.count > 3 && stream.site->original(3, stream.ids[stream.count - 1]).status == Code::Closed)
                    ++stream.exits;
            };
            ids[0] = site->stage_call(1, caller);
            ids[1] = site->stage_handler(3, 0, {lease, nullptr, nullptr, nullptr, KILN_GF_MODE_OVERRIDE, replace});
            if (!ids[0] || !ids[1] || !site->publish()) return false;
            for (unsigned i = 3; i < ids.size(); ++i) {
                if (i == 4) {
                    ids[2] = site->stage_call(2, lease);
                    if (!ids[2] || !site->publish()) return false;
                }
                const auto result = site->call(1, ids[0], {i, 7}, i % 2);
                if (result.status != Code::Ok || result.value != i + 7 || host.faults || count != i + 1) return false;
            }
            return host.original == ids.size() - 3 && exits == host.original;
        }
    };
    Stream first, second;
    bool other_ok{};
    std::thread worker([&] { other_ok = second.run(); });
    bool first_ok = first.run();
    worker.join();
    expect(first_ok && other_ok, "each invocation consumes exactly one original despite stale tokens");
    std::array<KilnHandle, 2 * (1025 + 3)> all{};
    auto next = std::copy(first.ids.begin(), first.ids.end(), all.begin());
    std::copy(second.ids.begin(), second.ids.end(), next);
    std::sort(all.begin(), all.end());
    expect(all.front() && std::adjacent_find(all.begin(), all.end()) == all.end(),
           "cross-thread original tokens never alias a ticket, prior block or another site");
}

struct PairProbe {
    struct Side {
        PairProbe* pair = nullptr;
        unsigned entered{}, exited{}, released{};
        bool deny{};
        Site::Lease lease() {
            return {this, [](void* c) noexcept {
                auto& side = *static_cast<Side*>(c);
                if (side.deny) return false;
                ++side.entered;
                return true;
            }, [](void* c) noexcept { ++static_cast<Side*>(c)->exited; }, [](void* c) noexcept {
                auto& side = *static_cast<Side*>(c);
                if (side.exited != side.entered || ++side.released != 1) std::abort();
            }};
        }
    } before, after;
    unsigned starts{}, finishes{}, disabled{}, flags{};
    bool fail_before{}, fail_after{};
    KilnHandle ticket{};
    static void disable(void* ctx) { ++static_cast<Side*>(ctx)->pair->disabled; }
    static int32_t start(void* ctx, Site::Edit*) {
        auto& self = *static_cast<Side*>(ctx)->pair;
        ++self.starts;
        return self.fail_before ? 0 : 1;
    }
    static int32_t finish(void* ctx, const Site::Outcome* outcome) {
        auto& self = *static_cast<Side*>(ctx)->pair;
        ++self.finishes;
        self.flags = outcome->flags;
        expect(self.before.entered == self.before.exited + 1 && self.after.entered == self.after.exited + 1 &&
               self.starts == self.finishes, "both leases held until matching cleanup");
        return self.fail_after ? 0 : 1;
    }
    void stage(Site& site, int priority) {
        before.pair = after.pair = this;
        ticket = site.stage_pair(8, priority,
            {before.lease(), disable, start, nullptr, KILN_GF_MODE_BEFORE},
            {after.lease(), nullptr, nullptr, finish, KILN_GF_MODE_AFTER});
        expect(ticket && !site.ready(8, ticket), "both halves stage together");
    }
};

void pair_cancellation() {
    unsigned serial = 0;
    Phase deny{Phase::Deny, 44, &serial};
    Right caller;
    PairProbe outer, inner;
    Host host(editing);
    caller.stage(host.site, 1);
    outer.stage(host.site, 30);
    expect(deny.attach(host.site, 7, 20, KILN_GF_MODE_CANCEL), "cancel between two pairs from a single owner");
    inner.stage(host.site, 10);
    host.site.publish();
    auto result = host.site.call(1, caller.token, {12, 7});
    expect(result.status == Code::Cancelled && !host.original && outer.starts == 1 && outer.finishes == 1 &&
           (outer.flags & KILN_GF_CALL_CANCELLED), "exact pair reached");
    expect(!inner.starts && !inner.finishes && !inner.before.entered && !inner.after.entered, "unreached pair does nothing");
    outer.after.deny = true;
    host.site.call(1, caller.token, {12, 7});
    expect(outer.starts == 1 && outer.finishes == 1 && outer.before.entered == 2 && outer.before.exited == 2 &&
           outer.after.entered == 1 && outer.after.exited == 1, "refused cleanup prevents entry");
}

void pair_retire(bool unwind, bool fallback) {
    Right caller;
    PairProbe pair;
    Host host(editing);
    caller.stage(host.site, 1);
    pair.stage(host.site, 10);
    host.site.publish();
    Block block;
    host.block = &block;
    host.unwind = unwind;
    bool closed{};
    std::thread remover([&] {
        wait_seen(block.in);
        closed = host.site.close(8, pair.ticket);
        host.site.publish();
        if (pair.before.released || pair.after.released || pair.before.exited || pair.after.exited ||
            host.site.ready(8, pair.ticket)) std::abort();
        block.resume.count_down();
    });
    try { host.site.call(1, caller.token, {12, 7}, fallback); expect(!unwind, "expected unwind"); }
    catch (uint32_t item) { expect(unwind && item == 12, "original unwind retained"); }
    remover.join();
    host.block = nullptr;
    host.unwind = false;
    expect(closed && pair.starts == 1 && pair.finishes == 1 && pair.before.exited == 1 && pair.after.exited == 1,
           "closing cannot skip cleanup");
    expect(bool(pair.flags & KILN_GF_CALL_UNWINDING) == unwind, "exact cleanup outcome");
    host.site.publish();
    host.site.call(1, caller.token, {12, 7});
    expect(pair.finishes == 1 && pair.before.released == 1 && pair.after.released == 1, "one cleanup then release");
}

void pair_fault(bool before, bool report_failure, bool fallback) {
    PairProbe pair;
    Right caller;
    unsigned serial = 0;
    Phase peer{Phase::Observe, 0, &serial};
    Host host(editing);
    host.report_failure = report_failure;
    caller.stage(host.site, 1);
    pair.fail_before = before;
    pair.fail_after = !before;
    pair.stage(host.site, 5);
    expect(peer.attach(host.site, 2, 0), "stage unaffected observer");
    host.site.publish();
    try {
        const auto result = host.site.call(1, caller.token, {12, 7}, fallback);
        expect(result.status == Code::Ok && result.value == 19 && peer.entries == 1 && peer.final.value == 19,
               "reporting a pair fault does not suppress the original or an unrelated observer");
    } catch (...) {
        expect(false, "a diagnostic failure cannot escape an action or strand a pair");
    }
    expect(pair.starts == 1 && pair.finishes == 1 && pair.disabled == 1 && host.faults == 1 &&
           pair.before.exited == 1 && pair.after.exited == 1, "fault closes both once without forgetting cleanup");
    host.site.call(1, caller.token, {12, 7}, fallback);
    expect(host.original == 2 && pair.starts == 1 && pair.finishes == 1 && !host.site.ready(8, pair.ticket) &&
           peer.entries == 2 && peer.exits == 2, "fault is terminal");
}

struct TapProbe {
    unsigned hits{}, entered{}, left{}, releases{}, disabled{};
    Site::Input last{};
    bool edit = false;
    bool throws = false;
    uint32_t replacement = 0;
    KilnHandle ticket{};
    static int32_t visit(void* context, Site::Input input, uint32_t* amount) {
        auto& self = *static_cast<TapProbe*>(context);
        ++self.hits;
        self.last = input;
        if (self.edit != bool(amount)) std::abort();
        if (amount) *amount = self.replacement;
        if (self.throws) throw 22;
        return 1;
    }
    KilnHandle stage(Site& site, KilnOwner owner, int priority) {
        Site::Lease lease{this, [](void* c) noexcept { ++static_cast<TapProbe*>(c)->entered; return true; },
            [](void* c) noexcept { ++static_cast<TapProbe*>(c)->left; },
            [](void* c) noexcept { ++static_cast<TapProbe*>(c)->releases; }};
        auto disable = [](void* c) { ++static_cast<TapProbe*>(c)->disabled; };
        return ticket = site.stage_tap(owner, priority, lease, visit, edit, disable);
    }
};

void owner_timing(bool fallback) {
    unsigned serial = 0;
    Host::Accounts totals;
    Phase before{Phase::Pass, 0, &serial}, after{Phase::After, 0, &serial}, broken{Phase::Throw, 0, &serial};
    Right caller;
    TapProbe tap;
    Host host(editing | KILN_GF_MODE_OVERRIDE | Site::observe_amount, &totals);
    auto& site = host.site;
    Replacement replacement{Replacement::Use, host, 4};
    caller.stage(site, 1);
    expect(before.attach(site, 6, 10) && after.attach(site, 6, 0) && broken.attach(site, 7, 5) &&
           tap.stage(site, 6, 0) && replacement.stage(-1), "stage with optional timing");
    site.publish();
    expect(totals.lookups == 5 && !totals.normal.read().calls, "resolve at setup, count only dispatch");
    for (unsigned i = 0; i < 2; ++i) {
        auto result = site.call(1, caller.token, {12, 7}, fallback);
        expect(result.status == Code::Ok && result.value == 24 && host.original == i + 1, "timed original called once");
        expect(site.sample({12, 7}, fallback).value == 7, "timed read-only tap");
    }
    expect(totals.normal.read().calls == 4 && totals.normal.read().ticks, "same target and owner share one account");
    expect(totals.broken.read().calls == 1 && host.faults == 1 && broken.disabled, "attribute handler throw once");
    expect(totals.caller.read().calls == 2 && totals.caller.read().ticks, "time the overriding owner");
    expect(totals.tap.read().calls == 2 && totals.tap.read().ticks && tap.hits == 2, "separate tap and entry accounts");
    expect(totals.lookups == 5, "no timing name lookups during dispatch");
}

void tap_throw_after_write(bool fallback, bool timed) {
    TapProbe first, bad, observed;
    Host::Accounts totals;
    Host host(editing | Site::observe_amount | Site::edit_amount, timed ? &totals : nullptr);
    auto& site = host.site;
    first.edit = bad.edit = bad.throws = true;
    first.replacement = 21;
    bad.replacement = 27;
    expect(first.stage(site, 6, 20) && bad.stage(site, 7, 10) && observed.stage(site, 6, 0), "tap write and throw");
    site.publish();
    for (int i = 0; i < 2; ++i) {
        auto result = site.sample({12, 7}, fallback);
        expect(result.status == Code::Ok && result.value == 21 && observed.last.item == 12 && observed.last.amount == 21,
               "a throw after a valid edit leaves no trace in later tap copies");
    }
    expect(first.hits == 2 && observed.hits == 2 && bad.hits == 1 && bad.disabled == 1 && host.faults == 1,
           "blame only the failing tap and preserve the other owner");
    expect(totals.lookups == (timed ? 3u : 0u) && totals.tap.read().calls == (timed ? 4u : 0u) &&
           totals.broken.read().calls == unsigned(timed), "identical guarded and typed visits");
}

void tap_rollback() {
    TapProbe seen, bad, good, sibling, denied;
    Right faulted;
    Host host(editing | Site::observe_amount | Site::edit_amount);
    Host readonly(editing | Site::observe_amount);
    Host none;
    auto& site = host.site;
    denied.edit = good.edit = bad.edit = true;
    good.replacement = 29;
    expect(!denied.stage(readonly.site, 1, 0) && !denied.releases, "read-only descriptor");
    expect(!denied.stage(none.site, 1, 0) && none.site.sample({12, 7}).status == Code::Unsupported, "undeclared tap");
    expect(good.stage(site, 1, 30) && bad.stage(site, 2, 20) && sibling.stage(site, 2, 10) && seen.stage(site, 3, 0),
           "tap rights");
    faulted.stage(site, 2);
    expect(!site.ready(1, good.ticket) && site.sample({12, 7}).value == 7 && !good.hits, "pending tap");
    auto generation = site.publish();
    auto result = site.sample({12, 7});
    expect(result.generation == generation && result.value == 29 && bad.last.amount == 29 && seen.last.item == 12 &&
           seen.last.amount == 29 && !host.original, "only validated amount changes");
    expect(host.faults == 1 && !sibling.hits && sibling.disabled == 1 && bad.disabled == 1 &&
           !site.ready(2, faulted.token) && !site.ready(2, sibling.ticket), "tap fault reaches all same-owner aliases");
    expect(site.sample({12, 7}, true).value == 29 && bad.hits == 1 && good.hits == 2 && seen.hits == 2, "one surviving chain");
    expect(site.close(1, good.ticket) && !site.close(1, good.ticket), "tap exact close");
    site.publish();
    expect(good.releases == 1 && bad.releases == 1 && sibling.releases == 1 && seen.left == seen.entered,
           "tap context cleanup");
}

void tap_replace(bool fallback) {
    TapProbe old, current;
    old.edit = current.edit = true;
    old.replacement = 18;
    current.replacement = 28;
    Host host(editing | Site::observe_amount | Site::edit_amount);
    auto& site = host.site;
    expect(old.stage(site, 3, 0) != 0, "original tap");
    auto generation = site.publish();
    Block block;
    std::thread replace([&] {
        wait_seen(block.in);
        if (!site.close(3, old.ticket) || !current.stage(site, 3, 0) || !site.publish() || old.releases) std::abort();
        block.resume.count_down();
    });
    auto result = site.sample({12, 7}, fallback, &block, Block::pause);
    replace.join();
    expect(result.generation == generation && result.value == 7 && !old.hits && !current.hits && old.releases == 1,
           "a captured tap never follows the replacement");
    expect(site.sample({12, 7}).value == 28 && current.hits == 1 && !site.ready(3, old.ticket), "next tap uses replacement");
}

void caller_slots(bool pin) {
    std::array<Right, 256> rights;
    Right overflow, replacement, foreign;
    Host host, second;
    auto& site = host.site;
    for (unsigned i = 0; i < rights.size(); ++i) rights[i].stage(site, 1 + i % 3);
    expect(!site.stage_call(1, overflow.lease()) && !overflow.releases, "full caller table retains rejected input");
    expect(site.publish(), "publish caller table");
    constexpr Site::Input in{12, 7};
    for (unsigned i = 0; i < rights.size(); ++i) {
        auto& right = rights[i];
        expect(site.ready(1 + i % 3, right.token) && site.call(1 + i % 3, right.token, in, pin).value == 19 &&
               right.entered == 1 && right.left == 1, "each ticket selects its own caller even for the same owner");
    }
    auto& middle = rights[126];
    expect(site.close(1, middle.token) && site.publish() && middle.releases == 1, "leave one empty slot");
    expect(!site.ready(1, middle.token) && site.call(1, middle.token, in, pin).status == Code::Closed,
           "hole cannot enter its previous lease");
    replacement.stage(site, 1);
    expect(replacement.token != middle.token && site.call(1, replacement.token, in, pin).status == Code::Closed,
           "replacement stays private until publication");
    expect(site.publish() && site.call(1, middle.token, in, pin).status == Code::Closed &&
           !site.close(1, middle.token) && !site.ready(1, middle.token), "stale generation cannot touch the replacement");
    foreign.stage(second.site, 1);
    second.site.publish();
    expect(site.call(1, foreign.token, in, pin).status == Code::Closed &&
           second.site.call(1, rights.front().token, in, pin).status == Code::Closed, "same slot on another site grants nothing");
    expect(site.call(1, replacement.token ^ 1u, in, pin).status == Code::Closed &&
           site.call(1, replacement.token, in, pin).value == 19 && replacement.entered == 1,
           "a changed slot cannot select a neighbor");
    expect(site.call(1, rights.back().token, in, pin).value == 19 && rights.back().entered == 2,
           "other callers do not move on close");
    const auto old = rights.front().token;
    expect(site.close(1, old) && site.publish() && rights.front().releases == 1 && !site.ready(1, old) &&
           site.call(1, old, in, pin).status == Code::Closed &&
           site.call(2, rights[1].token, in, pin).value == 19 && rights[1].entered == 2,
           "an empty first slot never shifts or exposes the following caller");
    overflow.stage(site, 1);
    expect(site.publish() && site.call(1, old, in, pin).status == Code::Closed &&
           site.call(1, overflow.token, in, pin).value == 19 && overflow.entered == 1 &&
           site.call(1, rights.back().token, in, pin).value == 19 && rights.back().entered == 3,
           "refilling the first slot preserves the original tail and rejects stale callers");
}

void churn() {
    Host host;
    for (unsigned i = 0; i < 1000; ++i) {
        Right a;
        a.stage(host.site, 3);
        host.site.publish();
        expect(host.site.call(3, a.token, {12, 7}, i % 2).value == 19, "churn call");
        expect(host.site.close(3, a.token), "churn close");
        host.site.publish();
        expect(a.releases == 1 && host.site.call(3, a.token, {12, 7}).status == Code::Closed, "churn retirement");
    }
}
}

void community_actions() {
    for (bool fallback : {true, false})
        for (bool timed : {true, false}) {
            no_handlers(fallback, timed);
            after_only(fallback, timed);
        }
    for (bool reverse : {true, false})
        for (bool fallback : {true, false}) { direct(reverse, fallback); retire(reverse, fallback); }
    churn();
    for (bool pin : {true, false}) caller_slots(pin);
    for (bool flag : {true, false}) {
        for (auto failure : {Phase::Throw, Phase::Corrupt, Phase::RejectProposal}) transactional_edits(failure, flag);
        cancellation(flag);
    }
    explicit_permissions();
    separate_ingress();
    for (auto mode : {Replacement::Use, Replacement::FailBefore, Replacement::FailAfter}) original_rights(mode);
    for (bool fail : {true, false}) original_unwind(fail);
    original_generations();
    pair_cancellation();
    tap_rollback();
    for (bool fallback : {true, false})
        for (bool timed : {true, false}) tap_throw_after_write(fallback, timed);
    for (bool fallback : {true, false}) owner_timing(fallback);
    for (bool fallback : {true, false}) tap_replace(fallback);
    for (bool flag : {true, false}) {
        for (bool fallback : {true, false}) {
            for (bool report_failure : {false, true}) pair_fault(flag, report_failure, fallback);
            pair_retire(flag, fallback);
        }
    }
    std::printf("community actions: %u checks passed\n", checks);
}
