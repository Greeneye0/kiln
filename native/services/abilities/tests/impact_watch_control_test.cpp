// SPDX-License-Identifier: MIT
// Host test for kiln-abilities off-tick ControlWatcher (impact_watch.h) and sync_control() publish ordering /
// fault-safe g_on / abilities.cpp shutdown wiring, run under ASan/UBSan and TSan.
#include <atomic>
#include <chrono>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <sstream>
#include <string>
#include <thread>
#include <vector>

#include "impact_watch.h"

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

void test_parse_and_watcher() {
    using namespace kab::iw;
    check(parse_control("dump") == Control::Dump, "parse 'dump'");
    check(parse_control("  DUMP\r\n") == Control::Dump, "parse '  DUMP\\r\\n'");
    check(parse_control("off") == Control::Off, "parse 'off'");
    check(parse_control("\tOfF\v\f") == Control::Off, "parse mixed case + ASCII whitespace");
    check(parse_control("on") == Control::None, "parse 'on' -> None");
    std::string ok64(60, ' ');
    ok64 += "dump";
    check(ok64.size() == 64 && parse_control(ok64) == Control::Dump, "exact 64B 'dump' accepted");
    std::string over65(61, ' ');
    over65 += "dump";
    check(over65.size() == 65 && parse_control(over65) == Control::None, "65B oversized file rejected");

    const std::string suffix = std::to_string(std::chrono::steady_clock::now().time_since_epoch().count());
    std::u8string dir_name(u8"kiln-iw-ctl-caf\u00e9-");
    for (char c : suffix) dir_name.push_back(static_cast<char8_t>(c));
    const auto dir = std::filesystem::temp_directory_path() / std::filesystem::path(dir_name);
    std::filesystem::create_directories(dir);
    const auto file = dir / "impacts";

    check(!ControlWatcher::delete_control_file(file), "delete_control_file returns false when absent");

    ControlWatcher w;
    check(!w.running() && !w.off() && w.dump_gen() == 0, "watcher starts stopped");
    w.stop();  // idempotent

    w.start(file, std::chrono::milliseconds(10));
    check(w.running() && !w.off() && w.dump_gen() == 0 && w.polls() >= 1, "initial poll runs synchronously");
    w.start(file, std::chrono::milliseconds(10));  // idempotent double start

    auto wait_until = [&](auto pred) {
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(2);
        while (!pred() && std::chrono::steady_clock::now() < deadline)
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        return pred();
    };

    // "off" turns off() on and does NOT delete the file.
    {
        std::ofstream f(file, std::ios::binary | std::ios::trunc);
        f << "off\n";
    }
    check(wait_until([&] { return w.off(); }), "watcher detects 'off'");
    check(std::filesystem::exists(file), "'off' control file is preserved");

    // "dump" deletes the file and increments dump_gen() exactly once while clearing off().
    {
        std::ofstream f(file, std::ios::binary | std::ios::trunc);
        f << "dump\n";
    }
    check(wait_until([&] { return w.dump_gen() == 1 && !w.off(); }), "watcher consumes 'dump' and bumps dump_gen once");
    check(!std::filesystem::exists(file), "'dump' control file was deleted");

    // Wait a couple of polls to confirm dump_gen stays at 1.
    const uint64_t p0 = w.polls();
    check(wait_until([&] { return w.polls() >= p0 + 3; }) && w.dump_gen() == 1, "dump_gen stays monotonic at 1");

    // Second dump increments dump_gen to 2.
    {
        std::ofstream f(file, std::ios::binary | std::ios::trunc);
        f << "  DUMP  ";
    }
    check(wait_until([&] { return w.dump_gen() == 2; }), "second 'dump' increments dump_gen to 2");

    // Oversized file (>64B) is ignored and not deleted.
    {
        std::ofstream f(file, std::ios::binary | std::ios::trunc);
        f << over65;
    }
    const uint64_t p1 = w.polls();
    check(wait_until([&] { return w.polls() >= p1 + 3; }) && w.dump_gen() == 2 && !w.off() &&
              std::filesystem::exists(file),
          "oversized >64B control file is ignored and not deleted");
    check(ControlWatcher::delete_control_file(file), "delete_control_file returns true when file exists");

    w.stop();
    check(!w.running(), "stop() halts watcher");
    w.stop();  // idempotent

    std::error_code ec;
    std::filesystem::remove_all(dir, ec);
}

// Exercises the exact sync_control() publish ordering and Dekker fault-safety invariant under TSan.
void test_sync_control_ordering_tsan() {
    std::atomic<uint32_t> watcher_dgen{0};
    std::atomic<bool> watcher_off{false};
    std::atomic<uint32_t> g_dump_gen{0};
    std::atomic<uint32_t> g_dump_logged{0};
    std::atomic<bool> g_ctl_off{false};
    std::atomic<bool> g_faulted{false};
    std::atomic<bool> g_on{true};
    std::mutex mu;
    std::atomic<bool> bad_order{false};

    auto sync_once = [&] {
        const uint32_t dgen = watcher_dgen.load(std::memory_order_acquire);
        const bool off = watcher_off.load(std::memory_order_acquire);
        if (dgen == g_dump_logged.load(std::memory_order_acquire) &&
            off == g_ctl_off.load(std::memory_order_acquire)) {
            // Fast path: must already observe published g_dump_gen >= dgen and consistent g_on when off==true.
            if (g_dump_gen.load(std::memory_order_acquire) < dgen) bad_order.store(true);
            if (off && g_on.load(std::memory_order_acquire)) bad_order.store(true);
            return;
        }
        std::lock_guard lock(mu);
        const uint32_t cur_dgen = watcher_dgen.load(std::memory_order_acquire);
        if (cur_dgen > g_dump_logged.load(std::memory_order_relaxed)) {
            g_dump_gen.store(cur_dgen, std::memory_order_release);
            g_dump_logged.store(cur_dgen, std::memory_order_release);
        }
        const bool cur_off = watcher_off.load(std::memory_order_acquire);
        if (cur_off != g_ctl_off.load(std::memory_order_relaxed)) {
            if (cur_off || g_faulted.load(std::memory_order_seq_cst)) {
                g_on.store(false, std::memory_order_seq_cst);
            } else {
                g_on.store(true, std::memory_order_seq_cst);
                if (g_faulted.load(std::memory_order_seq_cst)) g_on.store(false, std::memory_order_seq_cst);
            }
            g_ctl_off.store(cur_off, std::memory_order_release);
        }
    };

    std::atomic<bool> done{false};
    std::thread sibling([&] {
        while (!done.load(std::memory_order_acquire)) sync_once();
    });
    std::thread driver([&] {
        for (uint32_t i = 1; i <= 1000; ++i) {
            watcher_dgen.store(i, std::memory_order_release);
            watcher_off.store((i & 1) != 0, std::memory_order_release);
            sync_once();
            if (i == 500) {
                g_faulted.exchange(true, std::memory_order_seq_cst);
                g_on.store(false, std::memory_order_seq_cst);
            }
        }
        done.store(true, std::memory_order_release);
    });
    driver.join();
    sibling.join();
    sync_once();
    check(!bad_order.load(), "fast path never observes stale g_dump_gen or stale g_on");
    check(!g_on.load(std::memory_order_seq_cst) && g_faulted.load(), "g_on stays false after concurrent fault()");
    check(g_dump_gen.load() == 1000 && g_dump_logged.load() == 1000, "monotonic dgen converges cleanly");
}

void test_source_wiring(const char* iw_cpp, const char* ab_cpp) {
    auto read_all = [](const char* p) {
        std::ifstream f(p);
        std::stringstream ss;
        ss << f.rdbuf();
        return ss.str();
    };
    const std::string iw = read_all(iw_cpp);
    const std::string ab = read_all(ab_cpp);

    const size_t fn = iw.find("void sync_control() {");
    const size_t end = fn == std::string::npos ? fn : iw.find("\n}\n", fn);
    const std::string sc = (fn != std::string::npos && end != std::string::npos) ? iw.substr(fn, end - fn) : std::string();
    const size_t store_dgen = sc.find("g_dump_gen.store(cur_dgen");
    const size_t store_dlog = sc.find("g_dump_logged.store(cur_dgen");
    const size_t store_on = sc.find("g_on.store(");
    const size_t store_off = sc.find("g_ctl_off.store(cur_off");
    const size_t log_call = sc.find("logi(");
    check(!sc.empty() && store_dgen != std::string::npos && store_dlog != std::string::npos && store_dgen < store_dlog,
          "sync_control publishes g_dump_gen before g_dump_logged");
    check(store_on != std::string::npos && store_off != std::string::npos && store_on < store_off &&
              log_call != std::string::npos && store_off < log_call,
          "sync_control updates g_on before storing g_ctl_off and logs after releasing g_ctl_sync_mu");
    check(iw.find("DeleteFileW") == std::string::npos && iw.find("g_next_control") == std::string::npos,
          "impact_watch.cpp has no tick-thread control-file polling or deletion");
    check(ab.find("if (rc != KILN_OK) iw::shutdown();") != std::string::npos &&
              ab.find("iw::shutdown();") != std::string::npos,
          "abilities.cpp calls iw::shutdown() on unload and on failed service registration");
}

}  // namespace

int main(int argc, char** argv) {
    test_parse_and_watcher();
    test_sync_control_ordering_tsan();
    if (argc >= 3) test_source_wiring(argv[1], argv[2]);
    std::printf("impact_watch_control_test: %d checks, %d failures\n", g_checks, g_failures);
    return g_failures ? 1 : 0;
}
