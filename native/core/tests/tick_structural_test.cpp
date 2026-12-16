// SPDX-License-Identifier: MIT
// Host test for 33.10 Lane C structural tick perf (kiln-core):
//   - PostGates (tick_post.h): set/erase, snapshot() version consistency under mu_, prune_before() cutoff semantics,
//     and evaluate_post_gates() idle gating, mixed active/idle, dead-sub skipping, and fault isolation.
//   - ImpactControlWatcher (tick_control.h): ASCII whitespace/case parsing, 64B size limit, live off-tick polling,
//     non-ASCII paths, and clean idempotent start/stop lifecycle.
//   - Source wiring checks on tick.cpp and api.cpp.
// Usage: tick_structural_test <tick.cpp> <api.cpp>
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

#include "tick_control.h"
#include "tick_post.h"

namespace {

int g_checks = 0;
int g_failures = 0;

void check(bool ok, const char* what) {
    ++g_checks;
    if (!ok) {
        ++g_failures;
        std::fprintf(stderr, "FAIL: %s\n", what);
    }
}

struct FakeSub {
    KilnHandle handle = 0;
    KilnOwner owner = 1;
    std::atomic<bool> live{true};
};

uint32_t KILN_CALL gate_flag(void* user) {
    return static_cast<std::atomic<uint32_t>*>(user)->load(std::memory_order_acquire);
}
uint32_t KILN_CALL gate_zero(void*) { return 0; }
uint32_t KILN_CALL gate_one(void*) { return 1; }
uint32_t KILN_CALL gate_fault_marker(void*) { return 99; }

void test_post_gates_basic() {
    using namespace kiln::tick;
    PostGates gates;
    check(gates.version() == 1 && gates.size() == 0, "PostGates starts empty at version 1");

    auto s1 = std::make_shared<FakeSub>();
    s1->handle = 1;
    auto s2 = std::make_shared<FakeSub>();
    s2->handle = 2;
    auto s3 = std::make_shared<FakeSub>();
    s3->handle = 3;
    std::vector<std::shared_ptr<FakeSub>> subs{s1, s2, s3};

    std::atomic<uint32_t> f1{0}, f2{1};
    gates.set(1, &gate_flag, &f1);
    gates.set(2, &gate_flag, &f2);
    check(gates.size() == 2 && gates.version() == 3, "set() inserts gates and bumps version");

    std::vector<PostGate> snap;
    const uint64_t sv = gates.snapshot(subs, &snap);
    check(sv == gates.version() && snap.size() == 3 && snap[0].fn == &gate_flag && snap[0].user == &f1 &&
              snap[1].fn == &gate_flag && snap[1].user == &f2 && snap[2].fn == nullptr,
          "snapshot() aligns gates 1:1 with subs and returns matching version");

    // Clearing a gate via set(h, nullptr, nullptr) makes the subscriber unconditional again.
    gates.set(2, nullptr, nullptr);
    check(gates.size() == 1 && gates.version() == 4, "set(nullptr) erases gate and bumps version");
    const uint64_t sv2 = gates.snapshot(subs, &snap);
    check(sv2 == 4 && snap[0].fn == &gate_flag && snap[1].fn == nullptr && snap[2].fn == nullptr,
          "snapshot() reflects cleared gate");

    // erase() on missing handle returns false without bumping version; existing handle erases and bumps.
    check(!gates.erase(999) && gates.version() == 4, "erase() of absent handle does not bump version");
    check(gates.erase(1) && gates.size() == 0 && gates.version() == 5, "erase() removes existing handle and bumps version");
}

void test_post_gates_prune_before() {
    using namespace kiln::tick;
    PostGates gates;
    gates.set(1, &gate_zero, nullptr);  // live, < cutoff
    gates.set(2, &gate_zero, nullptr);  // dead, < cutoff -> must be pruned
    gates.set(3, &gate_zero, nullptr);  // dead, < cutoff -> must be pruned
    gates.set(5, &gate_one, nullptr);   // live, < cutoff
    gates.set(6, &gate_one, nullptr);   // concurrently added >= cutoff -> MUST be preserved!
    gates.set(7, &gate_one, nullptr);   // concurrently added >= cutoff -> MUST be preserved!

    auto s1 = std::make_shared<FakeSub>();
    s1->handle = 1;
    auto s5 = std::make_shared<FakeSub>();
    s5->handle = 5;
    std::vector<std::shared_ptr<FakeSub>> live{s1, s5};

    const uint64_t v_before = gates.version();
    const size_t pruned = gates.prune_before(6, live);
    check(pruned == 2 && gates.size() == 4 && gates.version() == v_before + 1,
          "prune_before() removes dead handles < cutoff and preserves live + handles >= cutoff");

    auto s6 = std::make_shared<FakeSub>();
    s6->handle = 6;
    auto s7 = std::make_shared<FakeSub>();
    s7->handle = 7;
    std::vector<std::shared_ptr<FakeSub>> all{s1, s5, s6, s7};
    std::vector<PostGate> snap;
    gates.snapshot(all, &snap);
    check(snap[0].fn == &gate_zero && snap[1].fn == &gate_one && snap[2].fn == &gate_one && snap[3].fn == &gate_one,
          "all preserved live and post-cutoff gates remain intact");

    // Pruning again with nothing to remove does not bump version.
    const uint64_t v_after = gates.version();
    check(gates.prune_before(6, live) == 0 && gates.version() == v_after,
          "no-op prune_before() returns 0 and leaves version unchanged");
}

void test_post_gates_snapshot_concurrency() {
    using namespace kiln::tick;
    PostGates gates;
    auto s1 = std::make_shared<FakeSub>();
    s1->handle = 1;
    std::vector<std::shared_ptr<FakeSub>> subs{s1};

    std::atomic<bool> stop{false};
    std::atomic<uint64_t> last_applied{0};

    std::thread writer([&] {
        for (uint64_t i = 1; i <= 2000; ++i) {
            gates.set(1, (i & 1) ? &gate_one : &gate_zero, reinterpret_cast<void*>(static_cast<uintptr_t>(i)));
            last_applied.store(i, std::memory_order_release);
        }
        stop.store(true, std::memory_order_release);
    });

    uint64_t cached_ver = 0;
    std::vector<PostGate> snap;
    uint64_t prev_user = 0;
    bool monotonic = true;
    while (!stop.load(std::memory_order_acquire)) {
        const uint64_t v = gates.version();
        if (v != cached_ver) {
            cached_ver = gates.snapshot(subs, &snap);
            const uint64_t u = reinterpret_cast<uintptr_t>(snap[0].user);
            if (u < prev_user) monotonic = false;
            prev_user = u;
        }
    }
    writer.join();
    // Final catch-up: if cached_ver == gates.version(), snap MUST already observe the final update (2000).
    if (gates.version() != cached_ver) {
        cached_ver = gates.snapshot(subs, &snap);
    }
    check(monotonic && cached_ver == gates.version() &&
              reinterpret_cast<uintptr_t>(snap[0].user) == 2000 && snap[0].fn == &gate_zero,
          "snapshot() returning version_ under mu_ never misses the final concurrent update");
}

void test_evaluate_post_gates() {
    using namespace kiln::tick;
    auto s1 = std::make_shared<FakeSub>();
    s1->handle = 1;
    auto s2 = std::make_shared<FakeSub>();
    s2->handle = 2;
    auto s3 = std::make_shared<FakeSub>();
    s3->handle = 3;
    std::vector<std::shared_ptr<FakeSub>> subs{s1, s2, s3};
    std::vector<uint8_t> want;

    auto ok_call = [](KilnPostWantFn fn, void* user, uint32_t* out, unsigned long*) {
        *out = fn(user);
        return true;
    };
    int faults = 0;
    auto no_fault = [&](const std::shared_ptr<FakeSub>&, unsigned long) { ++faults; };

    // All gated idle -> returns false (WaitWorldJobs skipped).
    std::vector<PostGate> all_idle{{&gate_zero, nullptr}, {&gate_zero, nullptr}, {&gate_zero, nullptr}};
    check(!evaluate_post_gates(subs, all_idle, &want, ok_call, no_fault) && want == std::vector<uint8_t>({0, 0, 0}) &&
              faults == 0,
          "all idle gated subscribers return false and skip WaitWorldJobs");

    // Mixed: s1 idle, s2 active, s3 unconditional -> returns true, s1 skipped, s2 and s3 active.
    std::vector<PostGate> mixed{{&gate_zero, nullptr}, {&gate_one, nullptr}, {nullptr, nullptr}};
    check(evaluate_post_gates(subs, mixed, &want, ok_call, no_fault) && want == std::vector<uint8_t>({0, 1, 1}),
          "mixed gates activate only active and unconditional subscribers");

    // Dead subscriber: not called and does not wake Post even if unconditional.
    s3->live.store(false, std::memory_order_release);
    std::vector<PostGate> dead_test{{&gate_zero, nullptr}, {&gate_zero, nullptr}, {nullptr, nullptr}};
    check(!evaluate_post_gates(subs, dead_test, &want, ok_call, no_fault) && want == std::vector<uint8_t>({0, 0, 0}),
          "dead unconditional subscriber does not wake Post");
    s3->live.store(true, std::memory_order_release);

    // Faulting gate on s2 disables s2 and still evaluates s3 cleanly.
    std::vector<PostGate> with_fault{{&gate_zero, nullptr}, {&gate_fault_marker, nullptr}, {&gate_one, nullptr}};
    auto fault_call = [](KilnPostWantFn fn, void* user, uint32_t* out, unsigned long* code) {
        if (fn == &gate_fault_marker) {
            *code = 0xC0000005ul;
            return false;
        }
        *out = fn(user);
        return true;
    };
    KilnHandle faulted_handle = 0;
    unsigned long faulted_code = 0;
    auto on_fault = [&](const std::shared_ptr<FakeSub>& s, unsigned long code) {
        ++faults;
        faulted_handle = s->handle;
        faulted_code = code;
        s->live.store(false, std::memory_order_release);
    };
    check(evaluate_post_gates(subs, with_fault, &want, fault_call, on_fault) && faults == 1 && faulted_handle == 2 &&
              faulted_code == 0xC0000005ul && !s2->live.load() && want == std::vector<uint8_t>({0, 0, 1}),
          "faulting gate removes faulting subscriber and continues evaluating remaining subscribers");
}

void test_impact_control_watcher() {
    using namespace kiln::tick;
    check(parse_impact_control_off("off"), "parse 'off'");
    check(parse_impact_control_off("  OFF\r\n"), "parse '  OFF\\r\\n'");
    check(parse_impact_control_off("\t\v\fOfF "), "parse ASCII whitespace + mixed case");
    check(!parse_impact_control_off("on"), "reject 'on'");
    check(!parse_impact_control_off("dump"), "reject 'dump'");
    check(!parse_impact_control_off(""), "reject empty");
    check(!parse_impact_control_off("off now"), "reject trailing tokens");
    // Exact 64B valid vs 65B oversized check.
    std::string ok64(61, ' ');
    ok64 += "off";
    check(ok64.size() == 64 && parse_impact_control_off(ok64), "64B padded 'off' is accepted");
    std::string over65(62, ' ');
    over65 += "off";
    check(over65.size() == 65 && !parse_impact_control_off(over65), "65B oversized 'off' is rejected");

    // Live filesystem polling with non-ASCII path + lifecycle checks.
    const std::string suffix = std::to_string(std::chrono::steady_clock::now().time_since_epoch().count());
    std::u8string dir_name(u8"kiln-tick-ctl-caf\u00e9-");
    for (char c : suffix) dir_name.push_back(static_cast<char8_t>(c));
    const auto dir = std::filesystem::temp_directory_path() / std::filesystem::path(dir_name);
    std::filesystem::create_directories(dir);
    const auto file = dir / "impacts";

    // Directory path must return false cleanly.
    check(!read_impact_control_off(dir), "directory path does not crash and returns false");

    ImpactControlWatcher w;
    check(!w.off() && !w.running(), "watcher starts inactive and off()==false");
    w.stop();  // idempotent before start

    // Start before file exists.
    w.start(file, std::chrono::milliseconds(10));
    check(w.running() && !w.off() && w.polls() >= 1, "start() performs synchronous initial poll");
    w.start(file, std::chrono::milliseconds(10));  // idempotent double start

    auto wait_until = [&](auto pred) {
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(2);
        while (!pred() && std::chrono::steady_clock::now() < deadline)
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        return pred();
    };

    // Write "off" -> watcher observes off() == true.
    {
        std::ofstream f(file, std::ios::binary);
        f << "  OFF\n";
    }
    check(wait_until([&] { return w.off(); }), "watcher detects 'off' file off-tick");

    // Write oversized (>64B) file containing "off" -> must turn off() back to false.
    {
        std::ofstream f(file, std::ios::binary | std::ios::trunc);
        f << over65;
    }
    check(wait_until([&] { return !w.off(); }), "watcher rejects >64B control file");

    // Restore valid 64B "off", then delete file -> off() returns to false.
    {
        std::ofstream f(file, std::ios::binary | std::ios::trunc);
        f << ok64;
    }
    check(wait_until([&] { return w.off(); }), "watcher accepts exact 64B 'off' file");
    std::filesystem::remove(file);
    check(wait_until([&] { return !w.off(); }), "watcher returns to false when file is removed");

    w.stop();
    check(!w.running(), "stop() halts background thread");
    w.stop();  // idempotent double stop

    // Write "off" while stopped, then restart -> synchronous initial poll observes true immediately.
    {
        std::ofstream f(file, std::ios::binary | std::ios::trunc);
        f << "off";
    }
    w.start(file, std::chrono::milliseconds(10));
    check(w.running() && w.off(), "restart immediately sees pre-existing 'off' file on initial poll");
    w.stop();

    std::error_code ec;
    std::filesystem::remove_all(dir, ec);
}

void test_source_wiring(const char* tick_path, const char* api_path) {
    auto read_all = [](const char* p) {
        std::ifstream f(p);
        std::stringstream ss;
        ss << f.rdbuf();
        return ss.str();
    };
    const std::string tick = read_all(tick_path);
    const std::string api = read_all(api_path);

    auto body = [](const std::string& src, const char* head) {
        const size_t fn = src.find(head);
        const size_t end = fn == std::string::npos ? fn : src.find("\n}\n", fn);
        return fn == std::string::npos || end == std::string::npos ? std::string() : src.substr(fn, end - fn);
    };

    const std::string set_gate = body(tick, "KilnResult KILN_CALL tick_post_set_gate(");
    const size_t h1 = set_gate.find("reg::has_post_tick(handle)");
    const size_t set_pos = set_gate.find("g_post_gates_store.set(handle, gate, user);");
    const size_t h2 = h1 == std::string::npos ? std::string::npos : set_gate.find("reg::has_post_tick(handle)", set_pos);
    const size_t erase_pos = h2 == std::string::npos ? std::string::npos : set_gate.find("g_post_gates_store.erase(handle);", h2);
    check(!set_gate.empty() && set_gate.find("handle == 0 || (handle & kHandleTag) != 0") != std::string::npos &&
              h1 != std::string::npos && set_pos != std::string::npos && h1 < set_pos && h2 != std::string::npos &&
              erase_pos != std::string::npos,
          "tick_post_set_gate validates handle and double-checks liveness after set()");

    const std::string eval_fn = body(tick, "bool eval_server_post_gates() {");
    const std::string step = body(tick, "uintptr_t server_step(");
    const size_t prune = step.find("g_post_gates_store.prune_before(post_cutoff, g_post);");
    const size_t eval = step.find("eval_server_post_gates()");
    const size_t wait = step.find("g_wait_jobs(storage");
    const size_t run_post = step.find("run(g_post, g_slots.post, info, te, &g_post_want);");
    check(!eval_fn.empty() && eval_fn.find("evaluate_post_gates(") != std::string::npos && !step.empty() &&
              prune != std::string::npos && eval != std::string::npos && wait != std::string::npos &&
              run_post != std::string::npos && eval < wait && wait < run_post &&
              step.find("if (any_post || window_clock::wants_end())") != std::string::npos,
          "server_step prunes stale gates, evaluates gates before WaitWorldJobs, and skips WaitWorldJobs when idle");

    const std::string unsub = body(api, "KilnResult KILN_CALL api_unsubscribe(");
    const size_t rem = unsub.find("reg::remove(handle)");
    const size_t er = unsub.find("tick::erase_post_gate(handle)");
    check(!unsub.empty() && rem != std::string::npos && er != std::string::npos && rem < er,
          "api_unsubscribe removes from registry first, then erases Post gate");

    check(tick.find("g_impact_ctl.start(paths().kiln / L\"control\" / L\"impacts\");") != std::string::npos &&
              tick.find("void shutdown() { g_impact_ctl.stop(); }") != std::string::npos,
          "tick::install starts ImpactControlWatcher and tick::shutdown stops it");
}

}  // namespace

int main(int argc, char** argv) {
    test_post_gates_basic();
    test_post_gates_prune_before();
    test_post_gates_snapshot_concurrency();
    test_evaluate_post_gates();
    test_impact_control_watcher();
    if (argc >= 3) test_source_wiring(argv[1], argv[2]);
    std::printf("tick_structural_test: %d checks, %d failures\n", g_checks, g_failures);
    return g_failures ? 1 : 0;
}
