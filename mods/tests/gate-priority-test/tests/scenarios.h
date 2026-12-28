// SPDX-License-Identifier: MIT
// gate-priority-test's scenarios over the fake Kiln of harness.h, shared by the host test and the Wine host.
#pragma once
#include "harness.h"

#include <cstdlib>

namespace harness {

// GATE_PRIORITY_SLOW=N (1..10) runs steps-60hz and slow-restore N times slower. steps-60hz: the same ~240 steps and ~165
// pairs with N times the time between updates, keeping the pair beat strictly inside (0.40..0.62) * update_us so a mod that
// ignores in_update cannot leapfrog the update window at any N. slow-restore: the same ~100 pairs with N times the restore, and N times the
// time a median hold may take, always half a restore: a hold that includes the restore is over it at any N.
inline int slower() {
    const char* v = std::getenv("GATE_PRIORITY_SLOW");
    const int n = v ? std::atoi(v) : 1;
    return n < 1 ? 1 : n > 10 ? 10 : n;
}

// The player's components: real ones from sigdb's reflection of the dedicated server, and synthetic ones whose names
// sort first, so a broken rule would pick them.
inline const std::vector<std::string> kAll = {
    "keen::ecs::AaKitUnionLike",     // 8 bytes, two fields overlap: refused (a union?)
    "keen::ecs::AbKitGap",           // 8 bytes, a gap alignment does not explain: refused
    "keen::ecs::AcKitEmpty",         // 1 byte, nothing reflected: refused
    "keen::ecs::ClientFishing",      // 8 bytes, padding 2..3: the pick (smallest, then by name)
    "keen::ecs::ClientInteractionQuery",  // 8 bytes, padding 5..7
    "keen::ecs::CallFactionsForHelp",     // 12 bytes, padding 6..7
    "keen::ecs::BossDisplay",             // 16 bytes, padding 10..11
    "keen::ecs::NetworkHealth",           // 8 bytes, no padding
    "keen::ecs::Health",                  // 40 bytes, an 8-byte base class and an array: no padding
    "keen::ecs::CurrentTransform",        // 56 bytes, tail padding, but the game tracks it: not writable
};
inline const std::vector<std::string> kNoPadding = {"keen::ecs::AaKitUnionLike", "keen::ecs::AbKitGap", "keen::ecs::AcKitEmpty",
                                                    "keen::ecs::NetworkHealth", "keen::ecs::Health"};

inline Scenario scenario(const std::string& name) {
    const std::string world = "world=" + guid_hex() + "\n";
    Scenario s;
    s.name = name;
    s.comps = kAll;
    s.seconds = 4.5;
    if (name == "write") {
        s.run_file = "# a short check\n" + world + "seconds=2\nwarmup=1\nrate=200\nlabel=host-check\n";
        s.game_writes_every = 4;
        s.game_target = "keen::ecs::ClientFishing";
    } else if (name == "steps-60hz") {
        // GitHub #58's server: 60 steps a second, each update (Pre to Post) 3 ms, longer than kit 1's 1 ms retry sleep.
        // Kit 1 locked onto the start of every update there (busy, latched to the next Pre, busy again) and stopped.
        const int n = slower();
        s.period_us = 16667 * n;
        s.update_us = 3000 * n;
        s.tail_us = 300 * n;
        // At n == 1 keep the stock 60 Hz / 50 pairs-per-second run unchanged. At n > 1 choose a pair spacing near
        // period_us + 0.75 * update_us so the phase beat stays strictly below update_us (a broken mod cannot leapfrog
        // updates) while warmup = n keeps ~240 server steps.
        const int target_us = s.period_us + (s.update_us * 3) / 4;
        const int rate = n == 1 ? 50 : std::max(1, (1'000'000 + target_us / 2) / target_us);
        s.run_file = world + "seconds=" + std::to_string(3 * n) + "\nwarmup=" + std::to_string(n) +
                     "\nrate=" + std::to_string(rate) + "\nlabel=steps-60hz\n";
        s.seconds = 1.5 + 4.0 * n;
    } else if (name == "tail-3ms") {
        // the same server, the engine keeping the Scene word 3 ms past Kiln's Post: a try right after the Post edge
        // is busy, so the kit must learn to wait longer after it
        s.run_file = world + "seconds=3\nwarmup=1\nrate=50\n";
        s.period_us = 16667;
        s.update_us = 3000;
        s.tail_us = 3000;
        s.seconds = 5.5;
    } else if (name == "hang") {
        // the update hangs in the Scene word for 12 s right after the first change (no Pre, no Post, no step): the
        // restore must not keep trying into the latch and must give up after its 10 s; the final restore then puts the
        // byte back once the steps run again
        s.run_file = world + "seconds=30\nwarmup=1\nrate=50\n";
        s.period_us = 16667;
        s.update_us = 3000;
        s.hang_after_write = 1;
        s.hang_ms = 12000;
        s.seconds = 16;
    } else if (name == "raise-off") {
        s.run_file = world + "seconds=2\nwarmup=1\nrate=200\n";
        s.raise = false;
    } else if (name == "slow-restore") {
        // every priority restore takes 3 ms (SetThreadPriority under Proton, or a preemption right after it; GitHub #58):
        // the files show it in restore_ns, apart from hold_ns, which ends at the Scene word's release (host only: the
        // restore is slowed through memory_host.cpp)
        const int n = slower();
        s.run_file = world + "seconds=" + std::to_string(2 * n) + "\nwarmup=1\nrate=" + std::to_string(50 / n) + "\n";
        s.restore_us = 3000 * n;
        s.seconds = 2.5 + 2.0 * n;
    } else if (name == "v1-stats") {
        // a Kiln before the restore counters (0.2.0-dev.30.2 and earlier): its hold includes the release and the
        // restore, and the files say so; the restore columns stay empty
        s.run_file = world + "seconds=2\nwarmup=1\nrate=200\n";
        s.v1_stats = true;
    } else if (name == "noop") {
        s.run_file = world + "seconds=2\nwarmup=1\nrate=200\nmode=noop\n";
    } else if (name == "named") {
        s.run_file = world + "component=BossDisplay\nseconds=2\nwarmup=1\nrate=200\n";
    } else if (name == "named-offset") {
        s.run_file = world + "component=keen::ecs::ClientInteractionQuery\noffset=6\nseconds=2\nwarmup=1\nrate=200\n";
    } else if (name == "named-field") {
        // a byte a field covers: refused even when the tester names it
        s.run_file = world + "component=keen::ecs::NetworkHealth\noffset=3\nseconds=2\nwarmup=1\nrate=200\n";
        s.seconds = 3;
    } else if (name == "uncertain-change" || name == "uncertain-restore") {
        // the first change (write 1) or the first restore (write 2) is written but cannot be proven
        s.run_file = world + "seconds=2\nwarmup=1\nrate=200\n";
        s.uncertain_write = name == "uncertain-change" ? 1 : 2;
        s.seconds = 3;
    } else if (name == "named-gap") {
        s.run_file = world + "component=keen::ecs::AbKitGap\nseconds=2\nwarmup=1\n";
        s.seconds = 3;
    } else if (name == "tracked") {
        s.run_file = world + "component=CurrentTransform\nseconds=2\nwarmup=1\n";
        s.seconds = 3;
    } else if (name == "no-padding") {
        s.run_file = world + "seconds=2\nwarmup=1\nrate=200\n";
        s.comps = kNoPadding;
    } else if (name == "other-world") {
        s.run_file = "world=00112233445566778899aabbccddeeff\nseconds=2\nwarmup=1\n";
        s.seconds = 3;
    } else if (name == "no-world") {
        s.run_file = "";
        s.seconds = 3;
    } else if (name == "no-file") {
        s.run_file = "<none>";
        s.seconds = 1;
    } else if (name == "bad-config") {
        s.run_file = "rate=0\nminutes=999\nfoo=1\nworld=not-a-guid\nmode=fast\njust text\n";
        s.seconds = 3;
    } else if (name == "stop") {
        s.run_file = world + "minutes=10\nwarmup=0\nrate=200\n";
        s.stop_after_ms = 1500;
    } else if (name == "stop-warmup") {
        s.run_file = world + "minutes=10\nwarmup=60\n";
        s.stop_after_ms = 1500;
    } else {
        s.name.clear();
    }
    return s;
}

struct Outcome {
    nlohmann::json run;
    std::vector<std::vector<std::string>> writes, steps, gate;
    std::string writes_header, steps_header, gate_header, writes_names, gate_names;
    bool has_run = false;
};
inline Outcome read_outcome(Rig& r) {
    Outcome o;
    const fs::path d = run_dir(r);
    if (d.empty()) return o;
    o.has_run = true;
    try {
        std::ifstream in(d / "run.json");
        o.run = nlohmann::json::parse(in);
    } catch (...) {
        o.run = nlohmann::json::object();
    }
    o.writes = csv(d / "writes.csv", &o.writes_header, &o.writes_names);
    o.steps = csv(d / "steps.csv", &o.steps_header);
    o.gate = csv(d / "gate.csv", &o.gate_header, &o.gate_names);
    return o;
}
inline size_t rows_where(const Outcome& o, const std::function<bool(const std::vector<std::string>&)>& f) {
    return static_cast<size_t>(std::count_if(o.writes.begin(), o.writes.end(), f));
}
// writes.csv: utc_ms,op,attempt,status,result,why,engine_reason,flags,hold_ns,call_ns,step,priority,post_step,since_post_ns,
// restore_ns (kit 3; empty when the Kiln's gate counters have no restore fields)
inline bool written(const std::vector<std::string>& w) { return w.size() > 7 && w[3] == "ok" && (std::stoul(w[7], nullptr, 16) & KILN_MUTATION_WRITTEN); }

// The whole component equals its initial bytes, except byte 0 of the game's target, which the game counted up.
inline bool untouched(Rig& r, const Scenario& sc, const std::string& name) {
    std::vector<uint8_t> want = r.initial.at(name);
    if (name == sc.game_target) want[0] = static_cast<uint8_t>(want[0] + r.game_changes.load());
    return bytes_of(r, name) == want;
}

inline void common_run_checks(Rig& r, const Scenario& sc, const Outcome& o, const std::string& component, uint32_t offset,
                              const std::string& mode) {
    const std::string k = sc.name + ": ";
    check(o.has_run && o.run.value("final", false), k + "run.json is final");
    check(o.run.value("component", "") == component && o.run.value("offset", -1) == static_cast<int>(offset),
          k + "the target is " + component + " byte " + std::to_string(offset) + " (got " + o.run.value("component", "?") +
              " byte " + std::to_string(o.run.value("offset", -1)) + ")");
    check(o.run.value("mode", "") == mode, k + "mode " + mode);
    check(o.run.value("end", "") == "the run's time is up", k + "the run ended on time: " + o.run.value("end", "?"));
    check(o.run.value("restored", false) && o.run.value("verified", false), k + "the byte is back and read back");
    const std::string raise = sc.raise ? "raise=on" : "raise=off";
    check(o.writes_header.find(raise) != std::string::npos && o.steps_header.find(raise) != std::string::npos &&
              o.gate_header.find(raise) != std::string::npos && o.run.value("raise", "") == (sc.raise ? "on" : "off"),
          k + "every file says " + raise);
    const size_t ok = rows_where(o, [](const auto& w) { return w.size() > 3 && w[3] == "ok"; });
    const size_t busy = rows_where(o, [](const auto& w) { return w.size() > 3 && w[3] == "busy"; });
    const size_t bad = rows_where(o, [](const auto& w) {
        return w.size() > 3 && w[3] != "ok" && w[3] != "busy" && w[3] != "conflict";
    });
    // counts that depend on the machine's load stay low: they prove the loop ran, the outcomes are checked apart
    check(ok > 20, k + "more than 20 exchanges succeeded (" + std::to_string(ok) + ")");
    check(busy > 0, k + "the frames made some busy (" + std::to_string(busy) + ")");
    check(bad == 0, k + "no other outcome (" + std::to_string(bad) + ")");
    check(o.writes_header.rfind("# gate-priority-test 3;", 0) == 0 && o.run.value("kit", "") == "3" &&
              std::all_of(o.writes.begin(), o.writes.end(), [](const auto& w) { return w.size() == 15; }) &&
              o.run.contains("post_edge_waits"),
          k + "kit 3's files: the header, run.json, 15 columns in writes.csv");
    // Where this Kiln ends a hold, from its gate counters (GitHub #58): at the Scene word's release with the priority
    // restore apart, or (a Kiln before the restore counters) at the end of the release, the restore included.
    const bool measured = !sc.v1_stats;
    const std::string hold = measured ? "scene-release" : "release-end";
    check(o.writes_header.find("; hold=" + hold) != std::string::npos && o.gate_header.find("; hold=" + hold) != std::string::npos &&
              o.run.value("hold_ends", "") == hold,
          k + "every file and run.json say hold=" + hold);
    check(o.writes_names.size() > 11 && o.writes_names.substr(o.writes_names.size() - 11) == ",restore_ns" &&
              o.gate_names.find(",view_failures,restores,restore_ns_total,restore_ns_max") != std::string::npos &&
              std::all_of(o.gate.begin(), o.gate.end(), [](const auto& r) { return r.size() == 15; }),
          k + "the restore columns: writes.csv's last, gate.csv's last three");
    const auto number = [](const std::string& s) { return !s.empty() && s.find_first_not_of("0123456789") == std::string::npos; };
    if (measured) {
        check(rows_where(o, [&](const auto& w) { return w.size() == 15 && !number(w[14]); }) == 0 &&
                  std::all_of(o.gate.begin(), o.gate.end(), [&](const auto& r) { return number(r[12]) && number(r[14]); }) &&
                  o.run.contains("restore_ns") && o.run["restore_ns"].value("n", 0) > 20,
              k + "restore_ns on every row and in run.json, the restore counters in gate.csv");
        // the raise on: every gate release restored the priority; off: never
        const size_t restored_rows = rows_where(o, [&](const auto& w) { return w.size() == 15 && w[3] == "ok" && w[14] != "0"; });
        const size_t ok_rows = rows_where(o, [](const auto& w) { return w.size() > 3 && w[3] == "ok"; });
        const uint64_t restores = o.gate.empty() ? 0 : std::stoull(o.gate.back()[12]);
        check(sc.raise ? restores > 0 : restores == 0 && restored_rows == 0,
              k + (sc.raise ? "the gate counted its restores (" + std::to_string(restores) + "; " +
                                  std::to_string(restored_rows) + " of " + std::to_string(ok_rows) + " ok rows timed one above 0 ns)"
                            : std::string("raise off: no restore, restore_ns 0 on every ok row")));
    } else {
        check(rows_where(o, [](const auto& w) { return w.size() == 15 && !w[14].empty(); }) == 0 &&
                  std::all_of(o.gate.begin(), o.gate.end(), [](const auto& r) { return r[12].empty() && r[14].empty(); }) &&
                  !o.run.contains("restore_ns"),
              k + "the restore columns empty, no restore_ns in run.json: this Kiln does not measure it");
    }
    // The busy latch (gate.cpp, keyed on the live step the server's Pre sets) answers this owner busy until the next
    // Pre, and that next update holds the gate until its Post: every retry after a busy answer must come in a later
    // server step, and almost none may meet the latch (engine reason 45, kiln-gate-busy-this-step).
    size_t same_step = 0;
    for (size_t i = 0; i + 1 < o.writes.size(); ++i)
        if (o.writes[i].size() > 10 && o.writes[i][3] == "busy" && o.writes[i + 1].size() > 10 &&
            std::stoull(o.writes[i + 1][10]) <= std::stoull(o.writes[i][10]))
            ++same_step;
    check(same_step == 0, k + "every try after a busy answer came in a later server step (" + std::to_string(same_step) +
                              " did not)");
    const size_t latched = rows_where(o, [](const auto& w) { return w.size() > 6 && w[6] == "45"; });
    check(latched <= 5, k + "at most 5 tries met the busy latch (" + std::to_string(latched) + " of " +
                            std::to_string(busy) + " busy answers)");
    check(rows_where(o, [](const auto& w) { return w.size() > 11 && w[11] != "-1"; }) == 0,
          k + "every call came from a below-normal thread (priority -1)");
    check(rows_where(o, [](const auto& w) { return w.size() > 8 && w[3] == "ok" && w[8] == "0"; }) == 0,
          k + "every successful exchange has a hold time");
    check(o.steps.size() > 200, k + "the steps were recorded (" + std::to_string(o.steps.size()) + ")");
    check(std::all_of(o.steps.begin(), o.steps.end(), [](const auto& s) { return s.size() == 4 && std::stoull(s[3]) >= std::stoull(s[2]); }),
          k + "every step's Post comes after its Pre");
    check(!o.gate.empty(), k + "gate counters recorded (" + std::to_string(o.gate.size()) + ")");
    for (const auto& c : sc.comps) check(untouched(r, sc, c), k + c + ": every byte as it was (the game's own change kept)");
    check(g_holds.load() > 0 && g_boosted_holds.load() == (sc.raise ? g_holds.load() : 0),
          k + (sc.raise ? "every hold ran above normal" : "no hold was raised") + " (" + std::to_string(g_boosted_holds.load()) +
              " of " + std::to_string(g_holds.load()) + ")");
    check(logs_with("gate-priority-test: done (the run's time is up)") == 1, k + "the summary line");
}

inline int run_scenario(const std::string& name, const std::string& sigdb, KilnNativeInitFn init) {
    const Scenario sc = scenario(name);
    if (sc.name.empty()) {
        std::printf("FAIL unknown scenario %s\n", name.c_str());
        return 2;
    }
    Rig r;
    if (!build(r, sc, sigdb)) {
        std::printf("FAIL no dedicated-server profile\n");
        return 1;
    }
    KilnNativeContext ctx{};
    ctx.size = sizeof ctx;
    ctx.abi_version = 1;
    ctx.api = &r.api;
    ctx.owner = 21;
    ctx.id = KilnStr{"gate-priority-test", 18};
    ctx.version = KilnStr{"1.0.0", 5};
    ctx.hooks_enabled = 1;
    check(init(&ctx) == KILN_NATIVE_INIT_OK, name + ": init");
    serve(r, sc);
    join_tasks();
    const Outcome o = read_outcome(r);
    const std::string k = name + ": ";
    if (name == "write") {
        common_run_checks(r, sc, o, "keen::ecs::ClientFishing", 2, "write");
        const size_t changes = rows_where(o, [](const auto& w) { return w[1] == "change" && written(w); });
        const size_t restores = rows_where(o, [](const auto& w) { return (w[1] == "restore" || w[1] == "final-restore") && written(w); });
        check(changes > 10 && changes == restores, k + "each change was put back (" + std::to_string(changes) + " changes, " +
                                                       std::to_string(restores) + " restores)");
        check(rows_where(o, [](const auto& w) { return w[3] == "conflict"; }) > 0 && r.game_changes.load() > 0,
              k + "the game's own changes came back as conflicts (" + std::to_string(r.game_changes.load()) + " changes)");
        check(o.run.value("label", "") == "host-check", k + "the label");
        check(logs_with("candidates, smallest first: keen::ecs::ClientFishing (8 bytes, byte 2), "
                        "keen::ecs::ClientInteractionQuery (8 bytes, byte 5), keen::ecs::CallFactionsForHelp (12 bytes, byte 6), "
                        "keen::ecs::BossDisplay (16 bytes, byte 10)") == 1,
              k + "the candidates: the union, the unexplained gaps, the empty type and the tracked one left out");
    } else if (name == "steps-60hz") {
        common_run_checks(r, sc, o, "keen::ecs::ClientFishing", 2, "write");
        const size_t changes = rows_where(o, [](const auto& w) { return w[1] == "change" && written(w); });
        check(changes >= 90, k + "at least 90 pairs changed the byte (" + std::to_string(changes) + ")");
        // a pair's first try comes between two updates: in the step of the last Post edge (no Pre since)
        const size_t firsts = rows_where(o, [](const auto& w) { return w[1] == "change" && w[2] == "0"; });
        const size_t between = rows_where(o, [](const auto& w) {
            return w.size() > 12 && w[1] == "change" && w[2] == "0" && w[10] == w[12];
        });
        check(firsts > 0 && between * 100 >= firsts * 95,
              k + "at least 95% of the pairs' first tries came between two updates (" + std::to_string(between) + " of " +
                  std::to_string(firsts) + ")");
    } else if (name == "tail-3ms") {
        common_run_checks(r, sc, o, "keen::ecs::ClientFishing", 2, "write");
        const size_t changes = rows_where(o, [](const auto& w) { return w[1] == "change" && written(w); });
        check(changes >= 90, k + "at least 90 pairs changed the byte (" + std::to_string(changes) + ")");
        // the largest learned wait it used: the current wait shrinks by 1/32 with every success and halves
        // when an update answers a try, so what it is at the run's end depends on the machine's load
        check(o.run.value("post_delay_max_ns", 0ull) >= 2'000'000ull,
              k + "the wait after a Post edge was learned and used: " + std::to_string(o.run.value("post_delay_max_ns", 0ull)) +
                  " ns at most, " + std::to_string(o.run.value("post_delay_ns", 0ull)) + " ns at the end");
    } else if (name == "hang") {
        const std::string end = o.run.value("end", "?");
        check(o.has_run && o.run.value("final", false) && end.rfind("the restore stayed busy: ", 0) == 0 &&
                  end.find("waits saw no server step for 250 ms (post_edge_timeouts)") != std::string::npos,
              k + "the restore gave up and says why: " + end);
        check(o.run.value("restored", false) && o.run.value("verified", false) && untouched(r, sc, "keen::ecs::ClientFishing"),
              k + "the final restore put the byte back once the steps ran again");
        const size_t restores = rows_where(o, [](const auto& w) { return w[1] == "restore" || w[1] == "final-restore"; });
        check(restores <= 4, k + "no tries into the latch while no step ran (" + std::to_string(restores) + " restore rows)");
        check(rows_where(o, [](const auto& w) { return w.size() > 6 && w[6] == "45"; }) <= 1, k + "at most one try met the latch");
        check(o.run.value("post_edge_timeouts", 0ull) >= 30, k + "the waits that saw no step are counted (" +
                                                                  std::to_string(o.run.value("post_edge_timeouts", 0ull)) + ")");
        const int64_t took = o.run.value("ended_utc_ms", int64_t{0}) - o.run.value("writes_from_utc_ms", int64_t{0});
        check(took >= 10'000 && took <= 25'000,
              k + "the restore's 10 s, then the final restore: " + std::to_string(took) + " ms (kiln.tasks' watchdog: 30 s)");
        check(logs_with("gate-priority-test: done (the restore stayed busy: ") == 1, k + "the summary line");
    } else if (name == "raise-off") {
        common_run_checks(r, sc, o, "keen::ecs::ClientFishing", 2, "write");
        check(logs_with("the priority raise is OFF for this run") == 1, k + "a warning says the raise is off");
    } else if (name == "slow-restore") {
        common_run_checks(r, sc, o, "keen::ecs::ClientFishing", 2, "write");
        // each restore is 3 ms or more: in restore_ns on every ok row; hold_ns ends at the Scene word's release, so
        // the median hold (microseconds of work) stays far below it
        const size_t ok = rows_where(o, [](const auto& w) { return w.size() > 3 && w[3] == "ok"; });
        const size_t slow = rows_where(o, [](const auto& w) { return w.size() == 15 && w[3] == "ok" && std::stoull(w[14]) >= 3'000'000; });
        check(ok > 20 && slow == ok, k + "every ok row's restore_ns is the 3 ms restore (" + std::to_string(slow) + " of " +
                                         std::to_string(ok) + ")");
        const auto part = [&](const char* key) { return o.run.value(key, nlohmann::json::object()).value("p50", 0ull); };
        const uint64_t restore_p50 = part("restore_ns"), hold_p50 = part("hold_ns");
        check(restore_p50 >= 3'000'000, k + "run.json: restore p50 " + std::to_string(restore_p50) + " ns");
        check(hold_p50 < 1'500'000ull * slower(),
              k + "run.json: hold p50 " + std::to_string(hold_p50) + " ns (not the restore)");
        check(!o.gate.empty() && std::stoull(o.gate.back()[14]) >= 3'000'000 &&
                  std::stoull(o.gate.back()[8]) < std::stoull(o.gate.back()[13]),
              k + "gate.csv: the longest restore 3 ms or more, the hold total below the restore total");
        check(logs_with("restore p50 ") == 1, k + "the summary line has the restore's percentiles");
    } else if (name == "v1-stats") {
        common_run_checks(r, sc, o, "keen::ecs::ClientFishing", 2, "write");
        check(logs_with("restore not measured (this Kiln's hold includes the release and the restore)") == 1,
              k + "the summary line says the restore is not measured");
    } else if (name == "noop") {
        check(o.has_run && o.run.value("mode", "") == "noop", k + "mode noop");
        const size_t ok = rows_where(o, [](const auto& w) { return w[3] == "ok"; });
        check(ok > 20 && rows_where(o, [](const auto& w) { return w[3] == "ok" && !(std::stoul(w[7], nullptr, 16) & KILN_MUTATION_NO_OP); }) == 0,
              k + "every successful exchange is a no-op (" + std::to_string(ok) + ")");
        check(rows_where(o, [](const auto& w) { return w[1] != "noop"; }) == 0, k + "nothing but no-op exchanges");
        for (const auto& c : sc.comps) check(untouched(r, sc, c), k + c + ": unchanged");
        check(o.run.value("restored", false) && o.run.value("verified", false), k + "nothing to put back");
    } else if (name == "named") {
        common_run_checks(r, sc, o, "keen::ecs::BossDisplay", 10, "write");
    } else if (name == "named-offset") {
        common_run_checks(r, sc, o, "keen::ecs::ClientInteractionQuery", 6, "write");
        check(o.run.value("pick", "") == "named in the run file, with its byte", k + "the tester's own byte");
    } else if (name == "named-field") {
        check(o.has_run && o.run.value("final", false) && o.writes.empty(), k + "the run did not start; nothing was written");
        check(o.run.value("end", "").find("offset= 3 is not a padding byte of keen::ecs::NetworkHealth") == 0,
              k + "why: " + o.run.value("end", "?"));
        check(g_holds.load() == 0, k + "the gate was never taken");
        for (const auto& c : sc.comps) check(untouched(r, sc, c), k + c + ": unchanged");
    } else if (name == "uncertain-change" || name == "uncertain-restore") {
        // kiln.world latched the target: no write can reach it again this session, so the run stops. Whether the byte
        // is back is what a read of the component shows, and run.json and the summary must say exactly that.
        const bool change = name == "uncertain-change";
        std::vector<uint8_t> want = r.initial.at("keen::ecs::ClientFishing");
        if (change) want[2] ^= 1;  // the unproven write was the change: it landed, and nothing may put it back
        check(bytes_of(r, "keen::ecs::ClientFishing") == want,
              k + (change ? "the unproven change left bit 0 of byte 2 changed" : "the unproven restore put the byte back"));
        check(rows_where(o, [](const auto& w) { return w.size() > 3 && w[3] == "uncertain"; }) >= 1, k + "an uncertain row");
        check(o.has_run && o.run.value("final", false) && o.run.value("restored", change) == !change &&
                  o.run.value("verified", change) == !change,
              k + (change ? "run.json says the byte is not back" : "run.json says the byte is back and read back"));
        check(o.run.value("end", "").find("uncertain") != std::string::npos, k + "why: " + o.run.value("end", "?"));
        check(logs_with(change ? "the last change could not be put back" : "the byte is back and read back") == 1,
              k + "the summary line says so");
        for (const auto& c : sc.comps)
            if (c != "keen::ecs::ClientFishing") check(untouched(r, sc, c), k + c + ": unchanged");
    } else if (name == "named-gap" || name == "tracked") {
        check(o.has_run && o.run.value("final", false) && o.writes.empty(), k + "the run did not start; nothing was written");
        const std::string why = name == "named-gap" ? "no padding byte we may use: a gap the alignment does not explain"
                                                    : "the write policy refuses it";
        check(o.run.value("end", "").find(why) == 0, k + "why: " + o.run.value("end", "?"));
        check(g_holds.load() == 0, k + "the gate was never taken");
        for (const auto& c : sc.comps) check(untouched(r, sc, c), k + c + ": unchanged");
    } else if (name == "no-padding") {
        check(o.has_run && o.run.value("mode", "") == "noop" && o.run.value("pick", "") == "no padding byte: no-op exchanges",
              k + "no component with padding: no-op exchanges instead");
        check(logs_with("no writable component of the player has a padding byte: it runs no-op exchanges instead") == 1,
              k + "a warning says so");
        check(rows_where(o, [](const auto& w) { return w[3] == "ok"; }) > 20, k + "the no-op exchanges ran");
        for (const auto& c : sc.comps) check(untouched(r, sc, c), k + c + ": unchanged");
    } else if (name == "other-world") {
        check(!o.has_run && g_holds.load() == 0, k + "no run, the gate never taken");
        check(logs_with("the run file names 00112233445566778899aabbccddeeff; the test stays off on this world") == 1,
              k + "one line says the test stays off on this world");
    } else if (name == "no-world") {
        check(!o.has_run && g_holds.load() == 0, k + "no run, the gate never taken");
        check(logs_with("this world is " + guid_hex() + "; put world=" + guid_hex()) == 1, k + "the world's GUID logged once");
    } else if (name == "no-file") {
        check(!o.has_run && r.host.pre.empty() && r.host.post.empty(), k + "nothing subscribed, no run");
        check(logs_with("no run file") == 1, k + "one line says there is no run file");
    } else if (name == "bad-config") {
        check(!o.has_run && g_holds.load() == 0, k + "no run");
        for (const char* w : {"rate= is not 1..1000", "minutes= is not 1..120", "unknown key foo", "world= is not a GUID",
                              "mode= is not write or noop", "a line without '='"})
            check(logs_with(std::string("run file: ") + w) == 1, k + "warned: " + w);
        check(logs_with("this world is " + guid_hex()) == 1, k + "an invalid world counts as none named");
    } else if (name == "stop-warmup") {
        check(o.has_run && o.run.value("end", "") == "the server world stopped" && o.writes.empty() && g_holds.load() == 0,
              k + "a stop before the first write ends the run, nothing written: " + o.run.value("end", "?"));
        check(o.steps.size() > 100, k + "the steps until the stop were recorded (" + std::to_string(o.steps.size()) + ")");
    } else if (name == "stop") {
        check(o.has_run && o.run.value("end", "") == "the server world stopped", k + "the run ended with the world: " +
                                                                                     o.run.value("end", "?"));
        // A stop between a change and its restore leaves the change in the dying world (an untracked padding byte, never
        // saved); the run says so. Either way no other bit moved.
        std::vector<uint8_t> want = r.initial.at("keen::ecs::ClientFishing");
        if (!o.run.value("restored", true)) want[2] ^= 1;
        check(bytes_of(r, "keen::ecs::ClientFishing") == want,
              k + (o.run.value("restored", true) ? "the last change was put back before the stop"
                                                 : "the stop came between a change and its restore, and the run says so"));
        check(rows_where(o, [](const auto& w) { return w[3] == "ok"; }) > 20, k + "writes ran until the stop");
    }
    const int failed = failures;
    std::error_code ec;
    fs::remove_all(r.root, ec);
    std::printf("%s: %d checks, %d failures\n", name.c_str(), checks, failed);
    return failed ? 1 : 0;
}

}  // namespace harness
