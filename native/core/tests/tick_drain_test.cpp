// SPDX-License-Identifier: MIT
// The core's world-stop drain per world kind (src/tick_drain.h) and hk_world_destroy's use of it (src/tick.cpp): the
// engine's WaitWorldJobs for the server and the client world before any STOPPING, the prediction world after the client
// world's wait. Host only: the decision is pure; tick.cpp is checked as source (its hooks need the game).
#include <cstdio>
#include <fstream>
#include <sstream>
#include <string>

#include "../src/tick_drain.h"
#include "../src/tick_watch.h"

namespace {
int checks = 0, failures = 0;
void check(bool ok, const char* what) {
    ++checks;
    if (!ok) {
        ++failures;
        std::printf("FAIL: %s\n", what);
    }
}
}  // namespace

int main(int argc, char** argv) {
    using kiln::tick::StopDrain;
    using kiln::tick::stop_drain_of;
    using kiln::tick::waits_before_stop;
    constexpr uint32_t S = KILN_WORLD_SERVER, P = KILN_WORLD_PREDICTION, C = KILN_WORLD_CLIENT;
    check(stop_drain_of(S, KILN_SIDE_SERVER, true, true, true) == StopDrain::Engine,
          "a dedicated server's world: drained by the engine");
    check(stop_drain_of(C, KILN_SIDE_SERVER, true, true, true) == StopDrain::NoWorld &&
              stop_drain_of(P, KILN_SIDE_SERVER, true, true, true) == StopDrain::NoWorld,
          "no client or prediction world in a dedicated server");
    check(stop_drain_of(S, KILN_SIDE_CLIENT, true, true, true) == StopDrain::Engine &&
              stop_drain_of(C, KILN_SIDE_CLIENT, true, true, true) == StopDrain::Engine &&
              stop_drain_of(P, KILN_SIDE_CLIENT, true, true, true) == StopDrain::Engine,
          "a client: every kind drained by the engine (the client world's own wait, the prediction world with it)");
    check(stop_drain_of(C, KILN_SIDE_CLIENT, true, true, false) == StopDrain::Bounded &&
              stop_drain_of(S, KILN_SIDE_SERVER, true, true, false) == StopDrain::Bounded,
          "without WaitWorldJobs: a bounded wait only");
    check(stop_drain_of(C, KILN_SIDE_CLIENT, false, true, true) == StopDrain::None &&
              stop_drain_of(S, KILN_SIDE_SERVER, true, false, true) == StopDrain::None,
          "a tick or destroy hook that is not there or faulted: no stop at all");
    check(stop_drain_of(7, KILN_SIDE_CLIENT, true, true, true) == StopDrain::NoWorld, "an unknown kind has no world");
    check(waits_before_stop(S) && waits_before_stop(C) && !waits_before_stop(P),
          "the server and the client world objects are waited; the prediction world is not a world object");

    // tick.cpp: hk_world_destroy waits (when WaitWorldJobs resolved) for every kind waits_before_stop names, before the
    // first STOPPING it dispatches (the prediction world's, then the world's own)
    if (argc < 2) {
        std::printf("usage: tick_drain_test <tick.cpp>\n");
        return 2;
    }
    std::ifstream in(argv[1]);
    std::stringstream ss;
    ss << in.rdbuf();
    const std::string src = ss.str();
    const size_t fn = src.find("void __fastcall hk_world_destroy(");
    const size_t end = fn == std::string::npos ? fn : src.find("\n}\n", fn);
    const std::string body = fn == std::string::npos || end == std::string::npos ? std::string() : src.substr(fn, end - fn);
    const size_t wait = body.find("if (waits_before_stop(kind) && g_wait_jobs) {");
    const size_t call = body.find("g_wait_jobs(world);", wait == std::string::npos ? 0 : wait);
    const size_t first_stop = body.find("dispatch_event(KILN_WORLD_STOPPING");
    check(!body.empty() && wait != std::string::npos && call != std::string::npos && first_stop != std::string::npos &&
              wait < first_stop && call < first_stop,
          "hk_world_destroy calls WaitWorldJobs for waits_before_stop kinds before any STOPPING");
    check(body.find("kind == KILN_WORLD_SERVER && g_wait_jobs") == std::string::npos,
          "hk_world_destroy no longer waits for the server world only");
    const auto entering = body.find("waiting for world jobs before STOPPING");
    check(entering != std::string::npos && entering < call,
          "the log identifies an engine wait even if it never returns");

    // The watch over that wait (tick_watch.h): a watchdog thread that only logs. Nothing before kFirstMs; then lines at
    // 5 s, 10 s, 20 s, 40 s of waiting (each twice as late), naming the world, the time and the busy queue; nothing once
    // the wait returned, and a new wait starts over.
    {
        kiln::tick::WaitWatch w;
        std::string line;
        check(!w.due(1000, &line), "watch: nothing while no wait runs");
        w.arm("client", 0x1234, 1000);
        check(!w.due(1000 + 4999, &line), "watch: no line before 5 s of waiting");
        check(w.due(1000 + 5000, &line) && line.find("tick: client world 0x1234: still waiting for world jobs before STOPPING "
                                                     "(WaitWorldJobs) after 5 s") != std::string::npos &&
                  line.find("the game's own job queue of this world is still busy") != std::string::npos &&
                  line.find("nothing is freed") != std::string::npos,
              "watch: after 5 s a line names the world, the time and the game's busy queue");
        check(!w.due(1000 + 5000, &line) && !w.due(1000 + 9999, &line), "watch: one line, not one per poll");
        check(w.due(1000 + 10000, &line) && line.find("after 10 s") != std::string::npos, "watch: the next line at 10 s");
        check(!w.due(1000 + 19999, &line) && w.due(1000 + 20000, &line) && line.find("after 20 s") != std::string::npos,
              "watch: then at 20 s (each twice as late: sparse)");
        check(w.due(1000 + 45000, &line) && line.find("after 45 s") != std::string::npos && !w.due(1000 + 89999, &line) &&
                  w.due(1000 + 90000, &line),
              "watch: a late poll says the time it saw, and the next one comes at twice that");
        check(w.disarm() == 5 && !w.due(1000 + 1e7, &line), "watch: once the wait returned nothing more is said");
        w.arm("server", 0x99, 50000);
        check(!w.due(54999, &line) && w.due(55000, &line) && line.find("server world 0x99") != std::string::npos &&
                  line.find("after 5 s") != std::string::npos && w.disarm() == 1,
              "watch: a new wait starts over");
    }
    // The server step's watch: asks once the step has stood still for 5 s, again every 5 s while no line was written,
    // and after a line only once a new step has begun. No world, or steps that go on: nothing.
    {
        using kiln::tick::StepWatch;
        StepWatch w;
        double still = 0;
        check(!w.due(false, 0, 0, &still) && !w.due(false, 0, 60000, &still), "step watch: nothing without a server world");
        check(!w.due(true, 0, 60250, &still) && !w.due(true, 0, 65249, &still) && w.due(true, 0, 65250, &still) && still == 5000,
              "step watch: a new world's time starts when it is seen");
        bool quiet = true;
        for (uint64_t step = 1; step <= 100; ++step) quiet &= !w.due(true, step, 70000 + 250.0 * static_cast<double>(step), &still);
        check(quiet, "step watch: quiet while steps go on");
        check(!w.due(true, 100, 99999, &still) && w.due(true, 100, 100000, &still) && still == 5000, "step watch: due after 5 s on one step");
        check(!w.due(true, 100, 104999, &still) && w.due(true, 100, 105000, &still) && still == 10000, "step watch: nothing was said, so it asks again 5 s later");
        w.said();
        check(!w.due(true, 100, 1e9, &still), "step watch: said once per standstill");
        check(!w.due(true, 101, 1e9 + 250, &still) && w.due(true, 101, 1e9 + 5250, &still) && still == 5000, "step watch: the next standstill counts anew");
        check(!w.due(false, 101, 1e9 + 6000, &still) && !w.due(true, 101, 1e9 + 12000, &still), "step watch: a world that ended ends the count");
        check(StepWatch::line(101, 5250, "mod:a/b (task 0x1, for 6 s)") ==
                  "tick: no server step for 5 s (the last one is step 101) while a mod's task runs: mod:a/b (task 0x1, for 6 s). If the "
                  "game stands still too, it may be waiting for that task; said once, nothing is stopped",
              "step watch: the line names the step, the time and the task, and claims no more than it knows");
        const size_t poll = src.find("void wait_watchdog() {");
        const std::string watchdog = poll == std::string::npos ? std::string() : src.substr(poll, src.find("\n}\n", poll) - poll);
        check(watchdog.find("steps.due(") < watchdog.find("tasks_svc::running_text(") && watchdog.find("steps.said()") != std::string::npos,
              "the watchdog thread asks for the running tasks only when the step stands still");
    }
    // tick.cpp arms the watch around the wait and says how long it took when it returns
    const size_t arm = body.find("g_wait_watch.arm(");
    const size_t disarm = body.find("g_wait_watch.disarm()");
    check(arm != std::string::npos && disarm != std::string::npos && arm < call && call < disarm,
          "hk_world_destroy arms the watch before WaitWorldJobs and disarms it after");
    check(src.find("std::thread(&wait_watchdog)") != std::string::npos && src.find("g_wait_watch.due(") != std::string::npos,
          "a watchdog thread polls the watch and logs what is due");
    std::printf("tick drain: %s %d checks, %d failures\n", failures ? "FAIL" : "PASS", checks, failures);
    return failures ? 1 : 0;
}
