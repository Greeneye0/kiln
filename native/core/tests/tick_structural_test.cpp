// SPDX-License-Identifier: MIT
// Host unit + TSan tests for Kiln 0.2.0-dev.33.10 structural native perf changes in kiln-core:
//   1. Off-tick kiln/control/impacts polling and clean thread teardown (src/tick_control.h)
//   2. Backwards-compatible lazy WaitWorldJobs / Post gating (src/tick_post.h + src/tick_post_internal.h)
//   3. Production wiring assertions in tick.cpp and api.cpp
#include "tick_control.h"
#include "tick_post.h"
#include "tick_post_internal.h"

#include <atomic>
#include <chrono>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <memory>
#include <sstream>
#include <string>
#include <thread>
#include <vector>

namespace {

int g_checks = 0;
int g_failures = 0;

void check(bool ok, const char* what) {
    ++g_checks;
    if (!ok) {
        ++g_failures;
        std::printf("FAIL: %s\n", what);
    }
}

struct FakeSub {
    KilnHandle handle = 0;
    std::atomic<bool> live{true};
    int ran = 0;
};

using SubPtr = std::shared_ptr<FakeSub>;

constexpr KilnHandle kFakeHandleTag = 1ull << 63;

bool wait_until(auto&& pred, int max_ms = 2000) {
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(max_ms);
    while (std::chrono::steady_clock::now() < deadline) {
        if (pred()) return true;
        std::this_thread::sleep_for(std::chrono::milliseconds(2));
    }
    return pred();
}

void write_text(const std::filesystem::path& p, const char* text) {
    std::ofstream f(p, std::ios::binary | std::ios::trunc);
    f << text;
    f.flush();
}

// ---- 1. Off-tick control-file watcher (tick_control.h) ----

void test_impact_control_parser() {
    check(!kiln::tick::parse_impact_control_off(""), "parser: empty is not off");
    check(kiln::tick::parse_impact_control_off("off"), "parser: exact 'off'");
    check(kiln::tick::parse_impact_control_off("  OFF\r\n"), "parser: whitespace + uppercase OFF");
    check(kiln::tick::parse_impact_control_off("\toff \n"), "parser: tabs + trailing space");
    check(!kiln::tick::parse_impact_control_off("off2"), "parser: trailing junk rejected");
    check(!kiln::tick::parse_impact_control_off("dump"), "parser: 'dump' is not off");
    check(!kiln::tick::parse_impact_control_off("on"), "parser: 'on' is not off");
}

void test_impact_control_watcher(const std::filesystem::path& dir) {
    const std::filesystem::path file = dir / "impacts";
    std::error_code ec;
    std::filesystem::remove(file, ec);

    {
        kiln::tick::ImpactControlWatcher w;
        check(!w.is_off(), "watcher: false before start");
        check(w.poll_count() == 0, "watcher: zero polls before start");

        // Empty path does not start a thread and safely stays false.
        w.start(std::filesystem::path{}, 10);
        check(w.poll_count() == 0 && !w.is_off(), "watcher: empty path is a no-op");

        w.start(file, 5);
        check(wait_until([&] { return w.poll_count() >= 1; }), "watcher: completes initial poll");
        check(!w.is_off(), "watcher: missing file -> false");

        // Write "off" -> watcher flips true off-tick without deleting the file.
        write_text(file, "off\n");
        check(wait_until([&] { return w.is_off(); }), "watcher: 'off' sets is_off() true");
        check(std::filesystem::exists(file), "watcher: 'off' file is not deleted");

        // Write "dump" -> is_off() flips false and the file is NOT deleted (left for kiln-abilities).
        write_text(file, "dump");
        check(wait_until([&] { return !w.is_off(); }), "watcher: 'dump' sets is_off() false");
        const uint64_t polls_after_dump = w.poll_count();
        check(wait_until([&] { return w.poll_count() >= polls_after_dump + 2; }), "watcher: keeps polling after 'dump'");
        check(std::filesystem::exists(file), "watcher: never deletes 'dump' file");

        // Write uppercase "  OFF \r\n" -> true, then remove file -> false.
        write_text(file, "  OFF \r\n");
        check(wait_until([&] { return w.is_off(); }), "watcher: uppercase '  OFF ' sets is_off() true");
        // Oversized file starting with "off" + padding + trailing junk must NOT false-positive via truncation.
        write_text(file, "off                                                              junk");
        check(wait_until([&] { return !w.is_off(); }), "watcher: oversized file with trailing junk is rejected");
        write_text(file, "off");
        check(wait_until([&] { return w.is_off(); }), "watcher: 'off' sets is_off() true again");
        std::filesystem::remove(file, ec);
        check(wait_until([&] { return !w.is_off(); }), "watcher: removing file flips is_off() false");

        // Concurrent readers + writer + idempotent stop (TSan stress).
        std::atomic<bool> stop_readers{false};
        std::atomic<uint64_t> reads{0};
        std::vector<std::thread> readers;
        for (int i = 0; i < 4; ++i) {
            readers.emplace_back([&] {
                while (!stop_readers.load(std::memory_order_acquire)) {
                    (void)w.is_off();
                    reads.fetch_add(1, std::memory_order_relaxed);
                }
            });
        }
        for (int round = 0; round < 6; ++round) {
            write_text(file, (round % 2 == 0) ? "off" : "on");
            std::this_thread::sleep_for(std::chrono::milliseconds(8));
        }
        std::filesystem::remove(file, ec);

        // Concurrent stop() calls must serialize cleanly with no deadlock or double-join.
        std::thread stopper([&] { w.stop(); });
        w.stop();
        stopper.join();
        stop_readers.store(true, std::memory_order_release);
        for (auto& th : readers) th.join();

        const uint64_t polls_stopped = w.poll_count();
        std::this_thread::sleep_for(std::chrono::milliseconds(20));
        check(w.poll_count() == polls_stopped, "watcher: stopped cleanly (no further polls)");
        check(reads.load() > 0, "watcher: concurrent readers executed without race");
        w.stop();  // idempotent repeat stop
    }

    // Repeated stop() -> start() on a different (missing) path resets stale is_off() immediately,
    // and pointing at a directory safely evaluates to false without crashing.
    {
        const std::filesystem::path missing = dir / "impacts-missing";
        const std::filesystem::path subdir = dir / "impacts-dir";
        std::filesystem::create_directories(subdir, ec);
        std::filesystem::remove(missing, ec);
        write_text(file, "off");

        kiln::tick::ImpactControlWatcher w;
        w.start(file, 5);
        check(wait_until([&] { return w.is_off(); }), "restart: first path reads 'off'");
        w.stop();
        w.start(missing, 60000);
        check(!w.is_off(), "restart: start() resets stale off_ before/across new path");
        w.stop();
        w.start(subdir, 5);
        const uint64_t p0 = w.poll_count();
        check(wait_until([&] { return w.poll_count() >= p0 + 1; }) && !w.is_off(),
              "watcher: directory path safely reports false");
        w.stop();
        std::filesystem::remove(subdir, ec);
    }

    // Rapid start/stop and RAII destructor shutdown (even with a long 60 s poll interval, stop wakes immediately via cv).
    const auto t0 = std::chrono::steady_clock::now();
    for (int i = 0; i < 4; ++i) {
        kiln::tick::ImpactControlWatcher w;
        w.start(file, 60000);
        check(wait_until([&] { return w.poll_count() >= 1; }), "watcher: 60s interval initial poll");
    }
    const auto elapsed_ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - t0).count();
    check(elapsed_ms < 2000, "watcher: destructor wakes cv immediately without waiting 60s");
    std::filesystem::remove(file, ec);
}

// ---- 2. Lazy WaitWorldJobs / Post gating (tick_post.h) ----

struct GateFlag {
    std::atomic<uint32_t> active{0};
    std::atomic<uint32_t> calls{0};
};

uint32_t KILN_CALL want_flag(const KilnTickInfo*, void* user) {
    auto* f = static_cast<GateFlag*>(user);
    f->calls.fetch_add(1, std::memory_order_relaxed);
    return f->active.load(std::memory_order_acquire);
}

uint32_t KILN_CALL want_fault(const KilnTickInfo*, void*) { return 0; }

void test_lazy_post_gating() {
    using namespace kiln::tick;

    PostGates gates;
    check(gates.set(0, &want_flag, nullptr, kFakeHandleTag) == KILN_ERR_INVALID_ARGUMENT,
          "PostGates: rejects handle 0");
    check(gates.set(kFakeHandleTag | 1ull, &want_flag, nullptr, kFakeHandleTag) == KILN_ERR_INVALID_ARGUMENT,
          "PostGates: rejects non-server tagged handle");

    KilnTickInfo info{};
    info.size = sizeof info;
    info.step = 1;

    auto normal_call = [](KilnTickPostWantFn fn, const KilnTickInfo* ti, void* u, uint32_t* out) {
        if (fn == &want_fault) return false;
        *out = fn(ti, u);
        return true;
    };

    std::vector<SubPtr> subs;
    std::vector<PostGate> snap;
    std::vector<uint8_t> pre_wanted;
    bool has_uncond = false;

    // (a) Empty subscribers: WaitWorldJobs skipped unless window_end is true.
    gates.snapshot(subs, snap, &has_uncond);
    check(!has_uncond, "empty subs: no unconditional sub");
    check(!evaluate_post_need(subs, snap, false, info, pre_wanted, normal_call, [](size_t) {}),
          "empty subs + no window_end -> skip WaitWorldJobs");
    check(evaluate_post_need(subs, snap, true, info, pre_wanted, normal_call, [](size_t) {}),
          "empty subs + window_end -> run WaitWorldJobs");

    // (b) Two gated services, both idle -> WaitWorldJobs skipped completely!
    auto s1 = std::make_shared<FakeSub>();
    s1->handle = 10;
    auto s2 = std::make_shared<FakeSub>();
    s2->handle = 11;
    subs = {s1, s2};

    GateFlag f1, f2;
    check(gates.set(s1->handle, &want_flag, &f1, kFakeHandleTag) == KILN_OK, "set gate s1");
    check(gates.set(s2->handle, &want_flag, &f2, kFakeHandleTag) == KILN_OK, "set gate s2");
    gates.snapshot(subs, snap, &has_uncond);
    check(!has_uncond, "all gated -> has_unconditional is false");
    check(!evaluate_post_need(subs, snap, false, info, pre_wanted, normal_call, [](size_t) {}),
          "all gated idle -> skip WaitWorldJobs");

    // (c) s2 becomes active -> WaitWorldJobs runs immediately; only s2 executes, s1 is skipped.
    f2.active.store(1, std::memory_order_release);
    check(evaluate_post_need(subs, snap, false, info, pre_wanted, normal_call, [](size_t) {}),
          "gated s2 active -> run WaitWorldJobs");
    check(!should_run_post_sub(0, s1, snap, pre_wanted, info, normal_call, [](size_t) {}),
          "idle gated s1 skipped after WaitWorldJobs");
    check(should_run_post_sub(1, s2, snap, pre_wanted, info, normal_call, [](size_t) {}),
          "active gated s2 runs after WaitWorldJobs");

    // (d) s2 wakes WaitWorldJobs, and during WaitWorldJobs s1's job completes and sets f1.active=1 -> s1 ALSO runs!
    f1.active.store(0, std::memory_order_release);
    f2.active.store(1, std::memory_order_release);
    check(evaluate_post_need(subs, snap, false, info, pre_wanted, normal_call, [](size_t) {}),
          "s2 wakes WaitWorldJobs while s1 idle");
    // Simulate world job finishing during WaitWorldJobs and activating s1.
    f1.active.store(1, std::memory_order_release);
    check(should_run_post_sub(0, s1, snap, pre_wanted, info, normal_call, [](size_t) {}),
          "s1 woken during WaitWorldJobs is re-checked and runs in the same step");
    check(should_run_post_sub(1, s2, snap, pre_wanted, info, normal_call, [](size_t) {}),
          "s2 still runs in the same step");

    // (e) Both return to idle -> WaitWorldJobs skipped again immediately.
    f1.active.store(0, std::memory_order_release);
    f2.active.store(0, std::memory_order_release);
    check(!evaluate_post_need(subs, snap, false, info, pre_wanted, normal_call, [](size_t) {}),
          "both return to idle -> WaitWorldJobs skipped again");

    // (f) window_end=true with all gated subs idle -> WaitWorldJobs runs, but idle gated subs are NOT invoked.
    check(evaluate_post_need(subs, snap, true, info, pre_wanted, normal_call, [](size_t) {}),
          "window_end=true wakes WaitWorldJobs even when gated subs are idle");
    check(!should_run_post_sub(0, s1, snap, pre_wanted, info, normal_call, [](size_t) {}) &&
              !should_run_post_sub(1, s2, snap, pre_wanted, info, normal_call, [](size_t) {}),
          "window_end=true does not invoke idle gated subs");

    // (g) Public / external subscriber (no gate, e.g. Kiln.Host when a managed mod has Post) -> always wakes WaitWorldJobs.
    auto pub = std::make_shared<FakeSub>();
    pub->handle = 12;
    subs = {s1, pub, s2};
    gates.snapshot(subs, snap, &has_uncond);
    check(has_uncond, "public sub present -> has_unconditional is true");
    f1.calls.store(0, std::memory_order_relaxed);
    f2.calls.store(0, std::memory_order_relaxed);
    check(evaluate_post_need(subs, snap, false, info, pre_wanted, normal_call, [](size_t) {}),
          "public sub present -> always wakes WaitWorldJobs");
    check(f1.calls.load() == 0 && f2.calls.load() == 0,
          "fast path: gated predicates not called before WaitWorldJobs when unconditional sub exists");
    f2.active.store(1, std::memory_order_release);
    check(!should_run_post_sub(0, s1, snap, pre_wanted, info, normal_call, [](size_t) {}),
          "mixed: idle gated s1 skipped");
    check(should_run_post_sub(1, pub, snap, pre_wanted, info, normal_call, [](size_t) {}),
          "mixed: public sub always runs");
    check(should_run_post_sub(2, s2, snap, pre_wanted, info, normal_call, [](size_t) {}),
          "mixed: active gated s2 runs");

    // (h) Unregistering public sub (e.g. managed mod unloads / AnyPost false) -> returns to lazy skipping.
    pub->live.store(false, std::memory_order_release);
    f2.active.store(0, std::memory_order_release);
    check(!evaluate_post_need(subs, snap, false, info, pre_wanted, normal_call, [](size_t) {}),
          "dead public sub ignored -> idle gated subs skip WaitWorldJobs");

    // (i) Clearing gate on s1 (set nullptr) restores unconditional WaitWorldJobs.
    subs = {s1, s2};
    check(gates.set(s1->handle, nullptr, nullptr, kFakeHandleTag) == KILN_OK, "clear gate s1");
    gates.snapshot(subs, snap, &has_uncond);
    check(has_uncond && evaluate_post_need(subs, snap, false, info, pre_wanted, normal_call, [](size_t) {}),
          "clearing gate makes s1 unconditional again");
    check(gates.set(s1->handle, &want_flag, &f1, kFakeHandleTag) == KILN_OK, "re-set gate s1");

    // (j) Faulting gate predicate invokes on_fault and skips that sub without breaking siblings.
    check(gates.set(s1->handle, &want_fault, nullptr, kFakeHandleTag) == KILN_OK, "set faulting gate on s1");
    gates.snapshot(subs, snap, &has_uncond);
    int faults = 0;
    size_t fault_idx = 999;
    f2.active.store(1, std::memory_order_release);
    const bool need = evaluate_post_need(
        subs, snap, false, info, pre_wanted, normal_call,
        [&](size_t idx) {
            ++faults;
            fault_idx = idx;
            subs[idx]->live.store(false, std::memory_order_release);
        });
    check(need && faults == 1 && fault_idx == 0, "faulting predicate reported and s2 still wakes WaitWorldJobs");
    check(!should_run_post_sub(0, s1, snap, pre_wanted, info, normal_call, [](size_t) {}),
          "faulted/dead s1 does not run");
    check(should_run_post_sub(1, s2, snap, pre_wanted, info, normal_call, [](size_t) {}),
          "healthy sibling s2 still runs after s1 gate fault");

    // (k) Race-free pruning: prune_before drops handles < watermark absent from live_subs (even handles never seen in
    //     a prior snapshot) while preserving concurrently registered handles >= watermark.
    auto s3 = std::make_shared<FakeSub>();
    s3->handle = 99;
    check(gates.set(50, &want_flag, &f1, kFakeHandleTag) == KILN_OK, "add short-lived handle 50 (< watermark)");
    check(gates.set(s3->handle, &want_flag, &f1, kFakeHandleTag) == KILN_OK, "add concurrent new handle s3 (>= watermark)");
    std::vector<SubPtr> next = {s2};  // s1 and 50 both departed before watermark 60; s3 is >= watermark 60
    gates.prune_before(60, next);
    check(gates.size() == 2, "prune_before removed s1 and short-lived 50 while preserving s2 and concurrent s3");
    std::vector<SubPtr> with_s3 = {s2, s3};
    const uint64_t snap_ver = gates.snapshot(with_s3, snap, &has_uncond);
    check(snap_ver == gates.version() && !has_uncond,
          "snapshot returns exact locked version and concurrent s3 kept its gate");
    // Clearing a non-existent gate is a no-op that does not unnecessarily bump version.
    check(gates.set(777, nullptr, nullptr, kFakeHandleTag) == KILN_OK && gates.version() == snap_ver,
          "clearing absent gate does not bump version");
}

void test_post_gates_tsan() {
    using namespace kiln::tick;
    PostGates gates;
    GateFlag flags[4];
    std::vector<SubPtr> subs;
    for (int i = 0; i < 4; ++i) {
        auto s = std::make_shared<FakeSub>();
        s->handle = static_cast<KilnHandle>(100 + i);
        subs.push_back(s);
        gates.set(s->handle, &want_flag, &flags[i], kFakeHandleTag);
    }

    std::atomic<bool> done{false};
    std::thread mutator([&] {
        for (int iter = 0; iter < 400; ++iter) {
            const int i = iter & 3;
            flags[i].active.store(static_cast<uint32_t>((iter >> 2) & 1), std::memory_order_release);
            if ((iter % 7) == 0) {
                gates.set(subs[i]->handle, nullptr, nullptr, kFakeHandleTag);
                gates.set(subs[i]->handle, &want_flag, &flags[i], kFakeHandleTag);
            }
            if ((iter % 13) == 0) {
                const KilnHandle temp_h = 500 + static_cast<KilnHandle>(iter);
                gates.set(temp_h, &want_flag, &flags[0], kFakeHandleTag);
                if ((iter % 26) == 0) {
                    gates.prune_before(temp_h + 1, subs);
                } else {
                    gates.erase(temp_h);
                }
            }
        }
        done.store(true, std::memory_order_release);
    });

    std::vector<PostGate> snap;
    std::vector<uint8_t> pre_wanted;
    uint64_t seen_ver = 0;
    KilnTickInfo info{};
    info.size = sizeof info;
    auto call = [](KilnTickPostWantFn fn, const KilnTickInfo* ti, void* u, uint32_t* out) {
        *out = fn(ti, u);
        return true;
    };
    int ticks = 0;
    while (!done.load(std::memory_order_acquire) || ticks < 100) {
        const uint64_t v = gates.version();
        if (v != seen_ver) {
            seen_ver = gates.snapshot(subs, snap, nullptr);
        }
        info.step = static_cast<uint64_t>(++ticks);
        if (evaluate_post_need(subs, snap, false, info, pre_wanted, call, [](size_t) {})) {
            for (size_t i = 0; i < subs.size(); ++i)
                (void)should_run_post_sub(i, subs[i], snap, pre_wanted, info, call, [](size_t) {});
        }
    }
    mutator.join();
    check(ticks >= 100, "PostGates TSan stress completed cleanly");
}

void test_source_wiring(const char* tick_cpp, const char* api_cpp) {
    auto read_all = [](const char* path) {
        std::ifstream f(path);
        std::stringstream ss;
        ss << f.rdbuf();
        return ss.str();
    };
    const std::string tick_src = read_all(tick_cpp);
    const std::string api_src = read_all(api_cpp);
    check(tick_src.find("tick_post_internal_table()") != std::string::npos &&
              tick_src.find("KILN_SERVICE(tick_post_internal") == std::string::npos,
          "tick.cpp exposes tick_post_internal_table() directly without polluting public KILN_SERVICE rows");
    check(tick_src.find("reg::has_tick_sub(handle, KILN_TICK_POST)") != std::string::npos &&
              tick_src.find("g_post_gates.prune_before(watermark, next_post)") != std::string::npos,
          "tick.cpp validates Post gate handles and prunes departed gates by watermark");
    check(tick_src.find("evaluate_post_need(") != std::string::npos && tick_src.find("should_run_post_sub(") != std::string::npos,
          "tick.cpp gates WaitWorldJobs and Post dispatch through evaluate_post_need / should_run_post_sub");
    check(api_src.find("KILN_TICK_POST_INTERNAL_SERVICE") != std::string::npos &&
              api_src.find("tick::erase_post_gate(handle)") != std::string::npos,
          "api.cpp serves+reserves kiln.internal.tick.post and erases gates on unsubscribe");
    check(api_src.find("tick::shutdown();") != std::string::npos,
          "api.cpp stops tick's background control watcher in unload_run()");
}

}  // namespace

int main(int argc, char** argv) {
    if (argc < 4) {
        std::printf("usage: tick_structural_test <tmp-dir> <tick.cpp> <api.cpp>\n");
        return 2;
    }
    test_impact_control_parser();
    test_impact_control_watcher(argv[1]);
    test_lazy_post_gating();
    test_post_gates_tsan();
    test_source_wiring(argv[2], argv[3]);
    std::printf("tick_structural_test: %d checks, %d failures\n", g_checks, g_failures);
    return g_failures ? 1 : 0;
}
