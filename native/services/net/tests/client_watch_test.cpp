// SPDX-License-Identifier: MIT
// kiln.net's client watch without the game (client_watch.h): when a silence of the game's receive step counts as a closed
// server connection, and that a game thread held by this game's own work (KR-36MA: a joined world's first step took 4 s)
// is no such silence, with an upper bound for a server that is gone while every step comes late. Run under ASan/UBSan and TSan
// by test-net-host.sh.
#include "../client_watch.h"

#include <cstdio>
#include <string>
#include <thread>

namespace {
int failures = 0;
void check(bool ok, const std::string& why) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", why.c_str());
    failures += !ok;
}
using knet::ClientWatch;

// One game frame at `t`: the client world's Pre, then the receive step (the order KR-36MA's log shows: kiln.net's Pre
// handler ran at the end of the held Pre, the receive step 70 ms later).
bool frame(ClientWatch& w, uint64_t t, bool receive = true) {
    const bool down = w.pre(t, true);
    if (receive) w.receive(t + 1);
    return down;
}

void test_steady() {
    ClientWatch w;
    bool down = false;
    for (uint64_t t = 1000; t < 60000; t += 16) down |= frame(w, t);
    check(!down, "a game that steps and receives every frame keeps its connection");
}

void test_server_gone() {
    ClientWatch w;
    for (uint64_t t = 1000; t <= 5000; t += 16) frame(w, t);
    uint64_t at = 0;
    for (uint64_t t = 5016; t < 20000 && !at; t += 16)
        if (frame(w, t, false)) at = t;
    check(at > 5001 + ClientWatch::kSilentMs && at <= 5001 + ClientWatch::kSilentMs + 16,
          "the world steps and the receive step stays silent: closed 3 s after its last call (at " + std::to_string(at) + ")");
    check(!w.pre(at + 16, false), "nothing to close when the connection is not up");
}

void test_held_first_step() {
    // KR-36MA: frames every 16 ms, then one Pre that comes 4 s after the one before (the world's first step after the join held
    // the thread: registries ready 1.6 s, content-ready callbacks 2.4 s), then frames again.
    ClientWatch w;
    for (uint64_t t = 1000; t <= 10000; t += 16) frame(w, t);
    const uint64_t held_end = 10000 + 16 + 4000;
    const bool closed = w.pre(held_end, true);
    check(!closed, "a Pre 4 s after the one before (this game's thread was held) does not close the connection");
    check(held_end - 10001 > ClientWatch::kSilentMs, "(the rule before took this for a closed connection: 4 s since the receive step)");
    w.receive(held_end + 70);
    bool down = false;
    for (uint64_t t = held_end + 16; t < held_end + 30000; t += 16) down |= frame(w, t);
    check(!down, "the receive step comes back after the held step: the connection stays up");
}

void test_held_then_server_gone() {
    // the thread was held and the server really is gone: closed once the world has stepped 3 s without a receive step
    ClientWatch w;
    for (uint64_t t = 1000; t <= 10000; t += 16) frame(w, t);
    const uint64_t held_end = 14016;
    check(!w.pre(held_end, true), "the held Pre itself closes nothing");
    uint64_t at = 0;
    for (uint64_t t = held_end + 16; t < held_end + 20000 && !at; t += 16)
        if (frame(w, t, false)) at = t;
    check(at > held_end + ClientWatch::kSilentMs && at <= held_end + ClientWatch::kSilentMs + 16,
          "then 3 s of steps without a receive step close it (at " + std::to_string(at - held_end) + " ms after the held Pre)");
}

void test_catch_up_steps() {
    // after a held frame the game may run several world steps back to back before its receive step: none of them closes it
    ClientWatch w;
    for (uint64_t t = 1000; t <= 10000; t += 16) frame(w, t);
    bool down = w.pre(15000, true);
    for (int i = 1; i <= 8; ++i) down |= w.pre(15000 + i, true);
    w.receive(15010);
    check(!down, "catch-up steps right after a held one do not close the connection");
}

void test_boundaries() {
    ClientWatch w;
    w.receive(1000);
    check(!w.pre(1000, true), "the first Pre: nothing silent yet");
    check(!w.pre(1000 + ClientWatch::kStallMs, true), "a Pre exactly kStallMs after the one before is no stall, and 1 s of silence closes nothing");
    bool early = false;
    for (uint64_t t = 2500; t <= 4000; t += 500) early |= w.pre(t, true);
    check(!early, "Pres 500 ms apart (no stall) up to 3 s of silence: still up");
    check(w.pre(1000 + ClientWatch::kSilentMs + 1, true), "the first Pre past 3 s of silence (not held: 1 ms after the one before) closes it");
}

void test_receive_newer_than_the_held_pre_is_kept() {
    // a receive step newer than the held Pre's own time is not moved back to it: the silence counts from the newer one
    ClientWatch w;
    w.pre(1000, true);
    w.receive(1000);
    w.receive(5000);
    check(!w.pre(4000, true), "the held Pre (3 s after the one before) closes nothing");
    uint64_t at = 0;
    for (uint64_t t = 4016; t < 20000 && !at; t += 16)
        if (w.pre(t, true)) at = t;
    check(at > 5000 + ClientWatch::kSilentMs && at <= 5000 + ClientWatch::kSilentMs + 16,
          "closed 3 s after the newer receive step (at " + std::to_string(at) + ")");
}

void test_next_world() {
    // a client world stops and the next one starts minutes later: its first Pre is no held one
    ClientWatch w;
    for (uint64_t t = 1000; t <= 5000; t += 16) frame(w, t);
    w.world_stopped();
    check(w.last_pre() == 0, "no Pre since the client world stopped");
    w.receive(300000);
    uint64_t held = 1;
    check(!w.pre(300016, true, &held) && held == 0, "the next world's first Pre: nothing held, nothing silent");
    const bool closed = w.pre(310000, true, &held);
    check(!closed && held == 310000 - 300016, "a Pre 10 s after the one before says how long the thread was held");
}

void test_held_in_the_worlds_first_step() {
    // the hold may sit in the client world's very first step (its registries ready at once): no Pre came before it, so the
    // receive steps of the loading screen are what the thread was last seen doing
    ClientWatch w;
    for (uint64_t t = 1000; t <= 10000; t += 16) w.receive(t);  // loading: receive steps, no world yet
    uint64_t held = 0;
    const bool closed = w.pre(14000, true, &held);
    check(!closed && held == 14000 - 9992, "a hold in the world's first step (4 s after the last receive step) closes nothing (held " +
                                               std::to_string(held) + " ms)");
    bool down = false;
    for (uint64_t t = 14016; t < 44000; t += 16) down |= frame(w, t);
    check(!down, "and the frames after it keep the connection");
}

void test_upper_bound_every_step_late() {
    // the server is gone and every step comes more than kStallMs after the one before (the game stalls over and over): each Pre
    // counts as held, so the 3 s silence never builds up; the upper bound still closes the connection
    ClientWatch w;
    for (uint64_t t = 1000; t <= 10000; t += 16) frame(w, t);
    const uint64_t last = 9993;
    uint64_t at = 0;
    for (uint64_t t = 10000 + 1500; t < 200000 && !at; t += 1500)
        if (w.pre(t, true)) at = t;
    check(at > last + ClientWatch::kMaxSilentMs && at <= last + ClientWatch::kMaxSilentMs + 1500,
          "steps 1.5 s apart and no receive step: closed once 30 s passed without one (at " + std::to_string(at - last) + " ms)");
}

void test_slow_frames_live_server() {
    // a game at under one frame a second whose receive step still runs every frame: every Pre is a held one, nothing closes
    ClientWatch w;
    bool down = false;
    for (uint64_t t = 1000; t < 600000; t += 1500) down |= frame(w, t);
    check(!down, "frames 1.5 s apart, each with its receive step: the connection stays for 10 minutes");
}

void test_one_hold_past_the_bound() {
    // a single hold longer than the upper bound: no receive step for that long, held thread or not, closes the connection
    ClientWatch w;
    for (uint64_t t = 1000; t <= 10000; t += 16) frame(w, t);
    uint64_t held = 0;
    const uint64_t end = 9993 + ClientWatch::kMaxSilentMs + 7;
    check(w.pre(end, true, &held) && held > ClientWatch::kMaxSilentMs, "a hold past 30 s closes the connection at its Pre");
    check(w.silence(end) == ClientWatch::kMaxSilentMs + 7 && w.silence(9000) == 0, "silence() counts from the receive step itself");
    ClientWatch v;
    for (uint64_t t = 1000; t <= 10000; t += 16) frame(v, t);
    check(!v.pre(9993 + ClientWatch::kMaxSilentMs, true), "a hold of exactly 30 s does not");
}

void test_concurrent() {
    // the receive step on one thread, the Pre on another (TSan). Only the receive thread moves the clock, so however the
    // threads are scheduled the Pre never sees more than 1 ms of silence: no torn or lost update may close the connection.
    ClientWatch w;
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> clock{1000};
    w.receive(1000);
    std::thread rx([&] {
        while (!stop.load()) w.receive(clock.fetch_add(1) + 1);
    });
    bool down = false;
    for (int i = 0; i < 200000; ++i) down |= w.pre(clock.load(), true);
    stop = true;
    rx.join();
    check(!down, "receive and Pre on two threads: a steady game keeps its connection");
}
}  // namespace

int main() {
    test_steady();
    test_server_gone();
    test_held_first_step();
    test_held_then_server_gone();
    test_catch_up_steps();
    test_boundaries();
    test_receive_newer_than_the_held_pre_is_kept();
    test_next_world();
    test_held_in_the_worlds_first_step();
    test_upper_bound_every_step_late();
    test_slow_frames_live_server();
    test_one_hold_past_the_bound();
    test_concurrent();
    std::printf("%s: %d failure(s)\n", failures ? "FAIL" : "PASS", failures);
    return failures ? 1 : 0;
}
