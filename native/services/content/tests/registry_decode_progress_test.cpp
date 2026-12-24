// SPDX-License-Identifier: MIT
// Host test of kc::registry::base_progress_view (registry/base_progress_view.h) under ASan/UBSan and ThreadSanitizer:
//  - KilnRegistryApi::decode_progress struct fill & size guards,
//  - 11-language window strings & width bounds,
//  - fast cache-hit silence (< 2 s shows nothing new),
//  - slow decode (> 2 s) on client (window + progress.json + log + restore) and dedicated server (no window, same
//    progress.json + log),
//  - hang safety (stalled counter emits zero progress.json writes so QUIET_MS catches real hangs),
//  - concurrent watcher thread + counter writer under TSan.
#include <atomic>
#include <chrono>
#include <cstdio>
#include <set>
#include <stdexcept>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#include "../registry/base_progress_view.h"
#include "../../../core/src/progress_file.h"

namespace {

using namespace kc::registry;
using namespace kc::registry::base_progress_view;

int g_checks = 0;
void check(bool ok, const std::string& why) {
    if (!ok) throw std::runtime_error(why);
    ++g_checks;
}

int display_cols(const std::string& s) {
    int cols = 0;
    size_t i = 0;
    while (i < s.size()) {
        const unsigned char b = static_cast<unsigned char>(s[i]);
        uint32_t cp = 0;
        size_t n = 0;
        if (b < 0x80) { cp = b; n = 1; }
        else if ((b & 0xe0) == 0xc0) { cp = b & 0x1f; n = 2; }
        else if ((b & 0xf0) == 0xe0) { cp = b & 0x0f; n = 3; }
        else if ((b & 0xf8) == 0xf0) { cp = b & 0x07; n = 4; }
        else return -1;
        if (i + n > s.size()) return -1;
        for (size_t k = 1; k < n; ++k) {
            const unsigned char c = static_cast<unsigned char>(s[i + k]);
            if ((c & 0xc0) != 0x80) return -1;
            cp = (cp << 6) | (c & 0x3f);
        }
        if ((n == 2 && cp < 0x80) || (n == 3 && cp < 0x800) || (n == 4 && (cp < 0x10000 || cp > 0x10ffff)) ||
            (cp >= 0xd800 && cp <= 0xdfff))
            return -1;
        const bool wide = (cp >= 0x1100 && cp <= 0x115f) || (cp >= 0x2e80 && cp <= 0xa4cf) ||
                          (cp >= 0xac00 && cp <= 0xd7a3) || (cp >= 0xf900 && cp <= 0xfaff) ||
                          (cp >= 0xfe10 && cp <= 0xfe6f) || (cp >= 0xff00 && cp <= 0xff60) ||
                          (cp >= 0xffe0 && cp <= 0xffe6) || (cp >= 0x20000 && cp <= 0x3fffd);
        cols += wide ? 2 : 1;
        i += n;
    }
    return cols;
}

void test_abi_fill() {
    base_progress::Counter c;
    check(fill_decode_progress(c.snapshot(), nullptr) == KILN_ERR_INVALID_ARGUMENT, "null out rejected");

    KilnRegistryDecodeProgress small{};
    small.size = sizeof(KilnRegistryDecodeProgress) - 4;
    check(fill_decode_progress(c.snapshot(), &small) == KILN_ERR_INVALID_ARGUMENT, "undersized struct rejected");

    KilnRegistryDecodeProgress out{};
    out.size = sizeof(out);
    check(fill_decode_progress(c.snapshot(), &out) == KILN_OK, "idle snapshot filled");
    check(out.size == 24 && out.active == 0 && out.done == 0 && out.total == 0 && out.percent == 0 && out.generation == 0,
          "idle fields match");

    c.begin(10000);
    c.set_done(6200);
    out.size = sizeof(out) + 16;  // larger future caller struct: accepted, size reports filled bytes
    check(fill_decode_progress(c.snapshot(), &out) == KILN_OK, "active snapshot filled");
    check(out.size == 24 && out.active == 1 && out.done == 6200 && out.total == 10000 && out.percent == 62 &&
              out.generation == 1,
          "active fields match");

    c.finish(true);
    out.size = sizeof(out);
    check(fill_decode_progress(c.snapshot(), &out) == KILN_OK, "finished snapshot filled");
    check(out.active == 0 && out.done == 10000 && out.total == 10000 && out.percent == 100 && out.generation == 1,
          "finished fields match");
}

void test_window_localization() {
    const uint16_t langs[] = {0x0409, 0x0407, 0x0c0a, 0x040c, 0x0410, 0x0411, 0x0412, 0x0415, 0x0416, 0x0419, 0x0804};
    std::set<std::string> titles, lines;
    for (const uint16_t id : langs) {
        const auto wt = window_text(id);
        const std::string title = wt.title;
        const std::string line = format_window_line(id, 62);
        const std::string line100 = format_window_line(id, 100);
        check(!title.empty() && title.size() <= 255 && line100.size() <= 255, "window text length");
        const int tc = display_cols(title), lc = display_cols(line100);
        check(tc > 0 && tc <= 40, "title fits 40 cols: " + title + " (" + std::to_string(tc) + ")");
        check(lc > 0 && lc <= 60, "line fits 60 cols: " + line100 + " (" + std::to_string(lc) + ")");
        check(line.find("62") != std::string::npos, "line contains percent: " + line);
        titles.insert(title);
        lines.insert(line);
    }
    check(titles.size() == 11 && lines.size() == 11, "11 distinct translations");
    check(format_decode_line(62) == "Reading the game's data after an update: 62 %", "canonical English line");
    check(format_window_line(0x0409, 62) == "Reading the game's data after an update: 62 %", "en-US window line");
    check(std::string(window_text(0x041d).title) == window_text(0x0409).title, "unknown locale falls back to English");
    check(std::string(window_text(0x0c07).title) == window_text(0x0407).title, "de-AT gets German");
    check(std::string(window_text(0x0404).title) == window_text(0x0804).title, "zh-TW gets Chinese");
    check(std::string(window_text(0x0816).title) == window_text(0x0416).title, "pt-PT gets Portuguese");
}

void test_fast_decode_shows_nothing_new() {
    base_progress::Counter c;
    uint64_t clock = 1000;
    int begins = 0, updates = 0, ends = 0, steps = 0, restores = 0, logs = 0;

    DecodeObserver::Callbacks cbs;
    cbs.clock_ms = [&] { return clock; };
    cbs.read_snapshot = [&] { return c.snapshot(); };
    cbs.window_begin = [&](const std::string&) { ++begins; return 9u; };
    cbs.window_update = [&](uint64_t, const std::string&, uint64_t, uint64_t) { ++updates; };
    cbs.window_end = [&](uint64_t) { ++ends; };
    cbs.progress_step = [&](const std::string&, const std::string&) { ++steps; };
    cbs.progress_restore = [&] { ++restores; };
    cbs.log = [&](const std::string&) { ++logs; };

    {
        DecodeObserver obs(cbs);
        c.begin(1000);
        c.set_done(400);
        clock = 1200;  // 200 ms elapsed: warm cache hit
        obs.poll_once();
        c.finish(true);
        clock = 1350;
        obs.poll_once();
    }
    check(begins == 0 && updates == 0 && ends == 0 && steps == 0 && restores == 0 && logs == 0,
          "cache hit < 500 ms emits nothing and never opens progress window");

    // 1.5 s decode: arms window timer at 500 ms (window itself stays hidden < 2 s), still zero progress.json / log!
    {
        DecodeObserver obs(cbs);
        c.begin(1000);
        c.set_done(500);
        clock += 600;
        obs.poll_once();
        clock += 1000;  // total 1600 ms < 2000 ms
        c.set_done(900);
        obs.poll_once();
        c.finish(true);
    }
    check(begins == 1 && ends == 1 && steps == 0 && restores == 0 && logs == 0,
          "decode < 2 s never writes progress.json or logs, and closes window handle cleanly");
}

void test_slow_decode_client_and_hang_safety() {
    base_progress::Counter c;
    uint64_t clock = 5000;
    uint64_t ended_task = 0;
    std::vector<std::pair<std::string, uint64_t>> win_updates;
    std::vector<std::pair<std::string, std::string>> step_updates;
    std::vector<std::string> logs;
    int restores = 0;

    DecodeObserver::Callbacks cbs;
    cbs.langid = 0x0407;  // German window, canonical English progress.json + log!
    cbs.clock_ms = [&] { return clock; };
    cbs.read_snapshot = [&] { return c.snapshot(); };
    cbs.window_begin = [&](const std::string&) { return 7u; };
    cbs.window_update = [&](uint64_t task, const std::string& text, uint64_t done, uint64_t total) {
        check(task == 7 && total == 100, "window task id & scale");
        win_updates.emplace_back(text, done);
    };
    cbs.window_end = [&](uint64_t task) { ended_task = task; };
    cbs.progress_step = [&](const std::string& label, const std::string& detail) {
        step_updates.emplace_back(label, detail);
    };
    cbs.progress_restore = [&] { ++restores; };
    cbs.log = [&](const std::string& line) { logs.push_back(line); };

    {
        DecodeObserver obs(cbs);
        c.begin(10000);
        c.set_done(3500);
        clock = 5600;  // +600 ms -> arms window only
        obs.poll_once();
        check(step_updates.empty() && logs.empty(), "still silent before 2 s");

        clock = 7000;  // +2000 ms -> first report at 35 %
        obs.poll_once();
        check(step_updates.size() == 1 && step_updates[0].first == kDecodeLabel && step_updates[0].second == "35 %",
              "first progress.json step at 35 %");
        check(logs.size() == 1 && logs[0] == "Reading the game's data after an update: 35 %", "first log at 35 %");
        check(!win_updates.empty() && win_updates.back().first == "Spieldaten werden nach einem Update gelesen: 35 %",
              "localized German window line");

        // Counter STALLS for 120 seconds (simulated real hang): must NOT emit any progress.json write or log!
        for (uint64_t dt = 1000; dt <= 120000; dt += 1000) {
            clock = 7000 + dt;
            obs.poll_once();
        }
        check(step_updates.size() == 1 && logs.size() == 1,
              "stalled counter writes nothing so QUIET_MS catches a real hang");

        // Counter advances slowly within the same 1 % (3500 -> 3520, still 35 %) after > 15 s: refreshes progress.json
        // so a slow PC never hits QUIET_MS while decoding is genuinely moving.
        c.set_done(3520);
        clock += 1000;
        obs.poll_once();
        check(step_updates.size() == 2 && step_updates.back().second == "35 %",
              "slow advancing counter within 1 % refreshes progress.json");

        // Counter resumes and advances to 62 % and 100 % (clamped to 99 % while still active).
        c.set_done(6200);
        clock += 1000;
        obs.poll_once();
        check(step_updates.size() == 3 && step_updates.back().second == "62 %", "resumed to 62 %");
        check(logs.size() == 2 && logs.back() == "Reading the game's data after an update: 62 %", "logged 62 %");

        c.set_done(10000);
        clock += 6000;
        obs.poll_once();
        check(step_updates.back().second == "99 %", "active decode clamps to 99 %");
        c.finish(true);
    }

    check(ended_task == 7, "window closed on stop");
    check(restores == 1, "progress.json restored on stop");
}

void test_dedicated_server_no_window() {
    base_progress::Counter c;
    uint64_t clock = 100;
    int win_updates = 0, win_ends = 0, restores = 0;
    std::vector<std::string> details, logs;

    DecodeObserver::Callbacks cbs;
    cbs.clock_ms = [&] { return clock; };
    cbs.read_snapshot = [&] { return c.snapshot(); };
    cbs.window_begin = [&](const std::string&) { return 0u; };  // dedicated server: no window
    cbs.window_update = [&](uint64_t, const std::string&, uint64_t, uint64_t) { ++win_updates; };
    cbs.window_end = [&](uint64_t) { ++win_ends; };
    cbs.progress_step = [&](const std::string& label, const std::string& detail) {
        check(label == kDecodeLabel, "server label");
        details.push_back(detail);
    };
    cbs.progress_restore = [&] { ++restores; };
    cbs.log = [&](const std::string& line) { logs.push_back(line); };

    {
        DecodeObserver obs(cbs);
        c.begin(100);
        c.set_done(62);
        clock = 2500;
        obs.poll_once();
        c.finish(true);
    }
    check(win_updates == 0 && win_ends == 0, "server never drives window");
    check(details.size() == 1 && details[0] == "62 %", "server updates progress.json");
    check(logs.size() == 1 && logs[0] == "Reading the game's data after an update: 62 %", "server prints log line");
    check(restores == 1, "server restores progress.json on finish");
}

void test_threaded_tsan() {
    base_progress::Counter c;
    std::atomic<int> step_count{0};
    std::atomic<int> log_count{0};
    std::atomic<int> restored{0};

    DecodeObserver::Callbacks cbs;
    cbs.read_snapshot = [&] { return c.snapshot(); };
    cbs.window_begin = [&](const std::string&) { return 0u; };
    cbs.progress_step = [&](const std::string&, const std::string&) { step_count.fetch_add(1, std::memory_order_relaxed); };
    cbs.progress_restore = [&] { restored.fetch_add(1, std::memory_order_relaxed); };
    cbs.log = [&](const std::string&) { log_count.fetch_add(1, std::memory_order_relaxed); };
    cbs.window_arm_ms = 5;
    cbs.show_delay_ms = 10;
    cbs.poll_interval_ms = 10;

    {
        DecodeObserver obs(std::move(cbs));
        obs.start();
        for (int gen = 0; gen < 2; ++gen) {
            base_progress::Scope sc(c, 500);
            for (uint32_t i = 0; i <= 500; i += 25) {
                sc.set_done(i);
                std::this_thread::sleep_for(std::chrono::milliseconds(2));
            }
            sc.mark_complete();
        }
    }
    check(step_count.load() > 0 && log_count.load() > 0 && restored.load() == 1,
          "threaded observer reported progress and restored cleanly");
}

void test_monotonic_percent_across_generations() {
    base_progress::Counter c;
    uint64_t clock = 1000;
    std::vector<uint64_t> win_pcts;
    std::vector<std::string> details;
    std::vector<std::string> logs;

    DecodeObserver::Callbacks cbs;
    cbs.clock_ms = [&] { return clock; };
    cbs.read_snapshot = [&] { return c.snapshot(); };
    cbs.window_begin = [&](const std::string&) { return 5u; };
    cbs.window_update = [&](uint64_t, const std::string&, uint64_t done, uint64_t) { win_pcts.push_back(done); };
    cbs.window_end = [&](uint64_t) {};
    cbs.progress_step = [&](const std::string&, const std::string& d) { details.push_back(d); };
    cbs.progress_restore = [&] {};
    cbs.log = [&](const std::string& l) { logs.push_back(l); };

    {
        DecodeObserver obs(cbs);
        // Gen 1 (incremental cache hash) reaches 50 % after 2 s, then misses and finishes.
        c.begin(10000);
        c.set_done(5000);
        clock = 3500;
        obs.poll_once();
        check(!details.empty() && details.back() == "50 %", "gen 1 reached 50 %");
        c.finish(false);

        // Gen 2 (full Model::fill fallback) begins at 0 % and climbs through 20 % -> 70 %.
        // Reported percent must NEVER go backward below 50 %.
        c.begin(10000);
        c.set_done(500);
        clock = 4000;
        obs.poll_once();
        check(win_pcts.back() >= 50, "window percent never went backward on gen 2 start");
        check(details.back() == "50 %", "progress.json percent never went backward on gen 2 start");
        for (const auto& l : logs)
            check(l.find(" 5 %") == std::string::npos && l.find(" 0 %") == std::string::npos,
                  "log never went backward on gen 2: " + l);

        // Still advancing in gen 2 at 20 % after 15 s: refreshes heartbeat at 50 % without regressing.
        c.set_done(2000);
        clock = 19500;
        obs.poll_once();
        check(details.size() == 2 && details.back() == "50 %", "gen 2 still heartbeats while catching up");

        // Once gen 2 passes 50 %, percent resumes climbing.
        c.set_done(7000);
        clock = 21000;
        obs.poll_once();
        check(details.back() == "70 %" && win_pcts.back() == 70, "percent climbs past high-water mark");
        c.finish(true);
    }
}

void test_real_progress_file_writer_heartbeat_and_hang() {
    using namespace kiln::progress_file;
    base_progress::Counter c;
    uint64_t clock = 1000;
    std::vector<std::string> files;
    Identity who{42, "1.0.0", "client", "2026-12-24T12:00:00.000Z"};
    Writer writer(
        Model(who, {"start", "mods", "content", "game"}),
        [&](const std::string& text) {
            files.push_back(text);
            return true;
        },
        [&] { return clock; },
        /*threaded=*/false);
    writer.first("start", 0);
    writer.pump();
    clock = 1000;
    writer.step("mods", "Waiting for the game to load the mods", "they load in the game's first menu frame");
    writer.loading();
    writer.pump();
    const size_t baseline_writes = files.size();

    DecodeObserver::Callbacks cbs;
    cbs.clock_ms = [&] { return clock; };
    cbs.read_snapshot = [&] { return c.snapshot(); };
    cbs.window_begin = [&](const std::string&) { return 0u; };
    cbs.progress_step = [&](const std::string& label, const std::string& detail) {
        writer.step("mods", label, detail, 0, 0);
        writer.pump();
    };
    cbs.progress_restore = [&] {
        writer.step("mods", "Waiting for the game to load the mods", "they load in the game's first menu frame", 0, 0);
        writer.pump();
    };

    {
        DecodeObserver obs(cbs);
        c.begin(10000);
        c.set_done(3500);
        clock = 3500;  // +2.5 s -> first decode write at 35 %
        obs.poll_once();
        check(files.size() == baseline_writes + 1, "first slow decode writes progress.json");

        // Slow moving decode within the SAME 1 % (3500 -> 3520 -> 3540) over 40 s:
        // must ACTUALLY rewrite progress.json via real Writer so QUIET_MS (60 s) never fires!
        c.set_done(3520);
        clock = 19000;  // +15.5 s
        obs.poll_once();
        check(files.size() == baseline_writes + 2,
              "heartbeat within same 1 % actually rewrites progress.json via real Writer");
        check(nlohmann::json::parse(files.back())["atMs"] == 19000, "heartbeat updates atMs");

        // Now STALL completely for 120 s (no counter change): Writer must emit ZERO new files!
        const size_t before_stall = files.size();
        for (uint64_t dt = 5000; dt <= 120000; dt += 5000) {
            clock = 19000 + dt;
            obs.poll_once();
            writer.pump();
        }
        check(files.size() == before_stall, "stalled decode emits zero progress.json writes");
        c.finish(true);
    }
    check(nlohmann::json::parse(files.back())["steps"].back()["label"] == "Waiting for the game to load the mods",
          "stop restores mods step label in progress.json");
}

}  // namespace

int main() {
    try {
        test_abi_fill();
        test_window_localization();
        test_fast_decode_shows_nothing_new();
        test_slow_decode_client_and_hang_safety();
        test_dedicated_server_no_window();
        test_threaded_tsan();
        test_monotonic_percent_across_generations();
        test_real_progress_file_writer_heartbeat_and_hang();
        std::printf("registry-decode-progress-test: %d checks passed\n", g_checks);
        return 0;
    } catch (const std::exception& e) {
        std::fprintf(stderr, "registry-decode-progress-test FAIL: %s\n", e.what());
        return 1;
    }
}
