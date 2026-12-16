// SPDX-License-Identifier: MIT
// Host unit + TSan tests for kiln-abilities' off-tick kiln/control/impacts watcher (impact_watch.h)
// and verification that impact_watch.cpp / abilities.cpp wire off-tick polling and clean shutdown.
#include "impact_watch.h"

#include <atomic>
#include <chrono>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <string>
#include <thread>
#include <vector>
#ifndef _WIN32
#include <unistd.h>
#endif

namespace {

int g_checks = 0;
int g_fail = 0;

void check(bool ok, const char* what) {
    ++g_checks;
    if (!ok) {
        ++g_fail;
        std::printf("FAIL: %s\n", what);
    }
}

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

void test_control_watcher(const std::filesystem::path& dir) {
    const std::filesystem::path file = dir / "impacts";
    std::error_code ec;
    std::filesystem::remove(file, ec);

    {
        kab::iw::ControlWatcher w;
        check(w.poll_count() == 0 && !w.off() && w.dump_gen() == 0, "initial state before start");

        // Empty path is safely ignored.
        w.start(std::filesystem::path{}, 10);
        check(w.poll_count() == 0, "empty path does not spawn thread");

        w.start(file, 5);
        check(wait_until([&] { return w.poll_count() >= 1; }), "initial poll completes");
        check(!w.off() && w.dump_gen() == 0, "missing file -> off=false, dump_gen=0");

        // "off" sets off() without deleting the file.
        write_text(file, "off");
        check(wait_until([&] { return w.off(); }), "'off' flips off() true");
        check(std::filesystem::exists(file), "'off' file is preserved");
        check(w.dump_gen() == 0, "'off' does not bump dump_gen");

        // Case-insensitive whitespace "  OFF \r\n" stays off.
        write_text(file, "  OFF \r\n");
        const uint64_t p0 = w.poll_count();
        check(wait_until([&] { return w.poll_count() >= p0 + 2; }) && w.off(), "uppercase '  OFF ' stays off");

        // "on" or file removal clears off().
        write_text(file, "on");
        check(wait_until([&] { return !w.off(); }), "'on' clears off()");
        write_text(file, "off");
        check(wait_until([&] { return w.off(); }), "re-enabling 'off'");
        std::filesystem::remove(file, ec);
        check(wait_until([&] { return !w.off(); }), "removing file clears off()");

        // "dump" consumes + deletes the file off-tick and increments dump_gen() once.
        write_text(file, "dump\n");
        check(wait_until([&] { return w.dump_gen() == 1; }), "'dump' bumps dump_gen to 1");
        check(wait_until([&] { return !std::filesystem::exists(file); }), "'dump' file deleted off-tick");
        const uint64_t p1 = w.poll_count();
        check(wait_until([&] { return w.poll_count() >= p1 + 3; }) && w.dump_gen() == 1 && !w.off(),
              "dump_gen does not re-fire once deleted");

        // Second "dump" bumps dump_gen to 2 and deletes again.
        write_text(file, "  DUMP ");
        check(wait_until([&] { return w.dump_gen() == 2 && !std::filesystem::exists(file); }),
              "second 'DUMP' bumps dump_gen to 2 and deletes file");

        // Oversized files with leading "off" / "dump" + trailing junk must NOT false-positive via truncation.
        write_text(file, "off                                                              junk");
        const uint64_t p_over1 = w.poll_count();
        check(wait_until([&] { return w.poll_count() >= p_over1 + 2; }) && !w.off(),
              "oversized 'off ... junk' is rejected");
        write_text(file, "dump                                                             junk");
        const uint64_t p_over2 = w.poll_count();
        check(wait_until([&] { return w.poll_count() >= p_over2 + 2; }) && w.dump_gen() == 2 &&
                  std::filesystem::exists(file),
              "oversized 'dump ... junk' is neither deleted nor triggers dump_gen");
        std::filesystem::remove(file, ec);

        // Concurrent readers + writer + concurrent stop() (TSan stress).
        std::atomic<bool> stop_readers{false};
        std::atomic<uint64_t> reads{0};
        std::vector<std::thread> readers;
        for (int i = 0; i < 4; ++i) {
            readers.emplace_back([&] {
                while (!stop_readers.load(std::memory_order_acquire)) {
                    (void)w.off();
                    (void)w.dump_gen();
                    reads.fetch_add(1, std::memory_order_relaxed);
                }
            });
        }
        for (int round = 0; round < 6; ++round) {
            write_text(file, (round % 3 == 0) ? "off" : (round % 3 == 1) ? "dump" : "on");
            std::this_thread::sleep_for(std::chrono::milliseconds(8));
        }
        std::filesystem::remove(file, ec);

        std::thread stopper([&] { w.stop(); });
        w.stop();
        stopper.join();
        stop_readers.store(true, std::memory_order_release);
        for (auto& th : readers) th.join();

        const uint64_t polls_stopped = w.poll_count();
        std::this_thread::sleep_for(std::chrono::milliseconds(20));
        check(w.poll_count() == polls_stopped && reads.load() > 0,
              "concurrent readers + concurrent stop() completed cleanly");
        w.stop();  // idempotent repeat stop
    }

    // Repeated stop() -> start() on a different missing path resets stale off() immediately.
    {
        const std::filesystem::path missing = dir / "impacts-missing";
        std::filesystem::remove(missing, ec);
        write_text(file, "off");
        kab::iw::ControlWatcher w;
        w.start(file, 5);
        check(wait_until([&] { return w.off(); }), "restart: initial path reads 'off'");
        w.stop();
        w.start(missing, 60000);
        check(!w.off(), "restart: start() resets stale off_ for new path");
        w.stop();
    }

#ifndef _WIN32
    // Undeletable "dump" file (read-only parent directory) must NOT spam dump_gen() on every poll.
    if (geteuid() != 0) {
        const std::filesystem::path ro_dir = dir / "ro_ctl";
        const std::filesystem::path ro_file = ro_dir / "impacts";
        std::filesystem::permissions(ro_dir, std::filesystem::perms::owner_all, ec);
        std::filesystem::remove_all(ro_dir, ec);
        std::filesystem::create_directories(ro_dir, ec);
        write_text(ro_file, "dump");
        std::filesystem::permissions(
            ro_dir, std::filesystem::perms::owner_read | std::filesystem::perms::owner_exec,
            std::filesystem::perm_options::replace, ec);

        kab::iw::ControlWatcher w;
        w.start(ro_file, 5);
        check(wait_until([&] { return w.poll_count() >= 4; }), "ro_dir: watcher polled multiple times");
        check(w.dump_gen() == 0 && std::filesystem::exists(ro_file),
              "ro_dir: undeletable 'dump' does NOT spam dump_gen()");

        // Restore write permission -> next poll deletes the file and bumps dump_gen() exactly once.
        std::filesystem::permissions(ro_dir, std::filesystem::perms::owner_all,
                                     std::filesystem::perm_options::replace, ec);
        check(wait_until([&] { return w.dump_gen() == 1 && !std::filesystem::exists(ro_file); }),
              "ro_dir: once writable, 'dump' deletes and signals dump_gen() once");
        w.stop();
        std::filesystem::remove_all(ro_dir, ec);
    }
#endif

    // Long poll interval (60 s) still shuts down immediately on stop / destructor.
    const auto t0 = std::chrono::steady_clock::now();
    for (int i = 0; i < 4; ++i) {
        kab::iw::ControlWatcher w;
        w.start(file, 60000);
        check(wait_until([&] { return w.poll_count() >= 1; }), "60s watcher completes initial poll");
    }
    const auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - t0).count();
    check(ms < 2000, "destructor wakes cv immediately without waiting 60s");
    std::filesystem::remove(file, ec);
}

void test_source_wiring(const char* impact_watch_cpp, const char* abilities_cpp) {
    auto read_all = [](const char* path) {
        std::ifstream f(path);
        std::stringstream ss;
        ss << f.rdbuf();
        return ss.str();
    };
    const std::string iw_src = read_all(impact_watch_cpp);
    const std::string ab_src = read_all(abilities_cpp);
    auto body = [&](const std::string& src, const char* head) {
        const size_t fn = src.find(head);
        const size_t end = fn == std::string::npos ? fn : src.find("\n}\n", fn);
        return fn == std::string::npos || end == std::string::npos ? std::string() : src.substr(fn, end - fn);
    };
    const std::string sync_fn = body(iw_src, "void sync_control(");
    const std::string step_fn = body(iw_src, "void step(");
    check(!sync_fn.empty() && sync_fn.find("CreateFileW") == std::string::npos &&
              sync_fn.find("ReadFile") == std::string::npos && sync_fn.find("DeleteFileW") == std::string::npos &&
              sync_fn.find("g_ctl_sync_mu") != std::string::npos,
          "sync_control performs zero sync file I/O and serializes transitions with g_ctl_sync_mu");
    check(!step_fn.empty() && step_fn.find("CreateFileW") == std::string::npos &&
              step_fn.find("ReadFile") == std::string::npos && step_fn.find("DeleteFileW") == std::string::npos,
          "impact_watch::step performs zero synchronous file I/O on tick thread");
    check(iw_src.find("void shutdown()") != std::string::npos && iw_src.find("g_ctl_watcher") != std::string::npos,
          "impact_watch.cpp manages off-tick ControlWatcher and stops it in shutdown()");
    check(ab_src.find("iw::shutdown();") != std::string::npos,
          "abilities.cpp stops impact_watch's background watcher on plugin unload");
}

}  // namespace

int main(int argc, char** argv) {
    if (argc < 4) {
        std::printf("usage: impact_watch_control_test <tmp-dir> <impact_watch.cpp> <abilities.cpp>\n");
        return 2;
    }
    test_control_watcher(argv[1]);
    test_source_wiring(argv[2], argv[3]);
    std::printf("impact_watch_control_test: %d checks, %d failures\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}
