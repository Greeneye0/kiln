// SPDX-License-Identifier: MIT
// Controlled action fixtures only. The private loader issues a separate checked
// permission for each binding, even when both aliases refer to the same action.
#include "services/community_site.h"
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
        block.resume.wait();
    }
};

struct Host {
    unsigned original{}, notifications{}, faults{};
    Block* block = nullptr;
    bool unwind = false;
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
    static void fault(void* ctx, KilnOwner, unsigned) { ++static_cast<Host*>(ctx)->faults; }
    explicit Host(uint32_t modes = KILN_GF_MODE_CALL | KILN_GF_MODE_OBSERVE)
        : site(this, action, fault, modes) {}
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
        block.in.wait();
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
    for (bool reverse : {true, false})
        for (bool fallback : {true, false}) { direct(reverse, fallback); retire(reverse, fallback); }
    churn();
    std::printf("community actions: %u checks passed\n", checks);
}
