// SPDX-License-Identifier: MIT
// The store for received messages (receive_store.h): the size rule, the lines, the game's line that sets off the warning,
// and the watch over the receive step. No game.
#include <cstdio>
#include <string>

#include "../receive_store.h"

namespace rs = knet::rstore;

namespace {

int g_failed = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    g_failed += !ok;
}
bool has(const std::string& s, const char* part) { return s.find(part) != std::string::npos; }

constexpr uint64_t M = rs::kMiB;
rs::Heap heap(uint64_t used_mib, uint64_t cap_mib = 210) { return {true, used_mib * M, cap_mib * M}; }
rs::Sizes game(uint64_t receive = M) { return {8 * M, receive, 16 * M}; }

void sizes() {
    // What the heap really holds when the session is made: 169.2 to 171.9 MiB in 117 players' logs (docs/re/network.md).
    for (uint64_t used : {uint64_t{169}, uint64_t{172}})
        check(rs::plan(game(), heap(used)).choice == rs::Choice::grow, "raised with what a running game has in that heap by then");
    const rs::Plan p = rs::plan(game(), heap(172));
    check(p.choice == rs::Choice::grow && p.have == M && p.size == 8 * M, "the game's 1 MiB is made 8 MiB");
    check(p.left == (210 - 172 - 32) * M, "what is left counts the session's three message heaps at the new size");
    for (uint64_t have : {uint64_t{512} * 1024, 2 * M, 8 * M, 16 * M, 50 * M}) {
        const rs::Plan q = rs::plan(game(have), heap(172));
        check(q.choice == rs::Choice::other_size && q.size == have, "a size that is not the game's own stays");
    }
    // 8 (send) + 8 (receive) + 16 (meta) taken, 4 must stay: 210 - 36 = 174 MiB may be in use
    check(rs::plan(game(), heap(174)).choice == rs::Choice::grow, "exactly 4 MiB left: raised");
    const rs::Plan full = rs::plan(game(), {true, 174 * M + 1, 210 * M});
    check(full.choice == rs::Choice::no_room && full.size == M, "less than 4 MiB left: the store stays the game's");
    check(rs::plan(game(), heap(210)).choice == rs::Choice::no_room, "a full heap: not raised");
    const rs::Plan unknown = rs::plan(game(), rs::Heap{});
    check(unknown.choice == rs::Choice::grow && unknown.size == 8 * M, "an unreadable heap does not stop it");
    check(rs::plan({0, M, 0}, heap(198)).choice == rs::Choice::grow, "without the other sizes only the store counts");
}

void lines() {
    const std::string grown = rs::made_line(rs::plan(game(), heap(169)));
    check(has(grown, "1 MiB raised to 8 MiB") && has(grown, "Game_ClientPermanent had 169 of 210 MiB in use"), "the raise, with the heap's fill");
    const std::string other = rs::made_line(rs::plan(game(16 * M), heap(169)));
    check(has(other, "is 16 MiB, not the game's own 1 MiB") && has(other, "Kiln leaves it"), "another's size: named, and left");
    const std::string small = rs::made_line(rs::plan(game(512 * 1024), rs::Heap{}));
    check(has(small, "512 KiB") && has(small, "could not be read"), "a smaller size is in KiB, an unreadable heap said");
    const std::string full = rs::made_line(rs::plan(game(), heap(190)));
    check(has(full, "stays 1 MiB") && has(full, "had 190 of 210 MiB in use") && has(full, "less than 4 MiB"), "too little room, said");

    const std::string w = rs::drop_warning(8 * M, 2233, "kiln.content: registries ready check", 1447.4);
    check(has(w, "its store for received messages (8 MiB) was full") && has(w, "main thread stood still for 2.2 s then") &&
              has(w, "\"kiln.content: registries ready check\" (1447 ms)") && has(w, "(Said once per world.)"),
          "the warning names the wait and the Kiln step");
    const std::string none = rs::drop_warning(M, 3100, "", 0);
    check(has(none, "stood still for 3.1 s then; no Kiln step of 50 ms or more"), "a wait without a Kiln step");
    const std::string small_part = rs::drop_warning(M, 3100, "mod.example in Pre", 60);
    check(has(small_part, "\"mod.example in Pre\" (60 ms, less than half of it)"), "a short step is not made the cause of a long wait");
    const std::string free_thread = rs::drop_warning(0, 0, "", 0);
    check(!has(free_thread, "MiB") && has(free_thread, "was not seen to wait"), "no wait seen, no size known");
    check(rs::is_drop_line("[session] Drop received message! Out of Memory"), "the game's line");
    check(rs::is_drop_line("[session] Failed to allocate target message for oversize messsage, because of out of memory. Message size: 3698."),
          "a part of a large message without room is the same full store (a player's first line)");
    check(rs::is_drop_line("[E 00:01:45,805] 12x: [session] Drop received message! Out of Memory"), "with what the game puts before it");
    check(!rs::is_drop_line("a player wrote: Drop received message! Out of Memory"), "not the words alone");
    check(!rs::is_drop_line("[session] Failed to store received message on channel 'x'."), "the channel limit is another line");
    check(!rs::is_drop_line("[session] Ack reliable received (out of memory)"), "nor another out of memory line");
}

void watch() {
    uint64_t held = 1, since = 1;
    const uintptr_t gc = 0x1000;
    {
        rs::DropWatch w;
        for (uint64_t t = 1000; t < 2000; t += 16) w.step(t, gc, &held, &since);
        check(!w.step(2000, gc, &held, &since), "no line, no warning");
        w.dropped();  // the thread is held from 2000 to 4200; the line comes during it
        check(w.step(4200, gc, &held, &since) && held == 2200 && since == 2000, "warned at the next step, with the wait");
        w.dropped();
        check(!w.step(4216, gc, &held, &since), "once per world");
        w.world_stopped();
        w.dropped();
        check(w.step(4232, gc, &held, &since), "the next world warns again");
    }
    {
        rs::DropWatch w;  // the line arrives after the thread is back
        w.step(1000, gc, &held, &since);
        w.step(3500, gc, &held, &since);
        w.step(3516, gc, &held, &since);
        w.dropped();
        check(w.step(3532, gc, &held, &since) && held == 2500 && since == 1000, "a late line still gets the wait that just ended");
    }
    {
        rs::DropWatch w;  // an old wait explains nothing
        w.step(1000, gc, &held, &since);
        w.step(3000, gc, &held, &since);
        for (uint64_t t = 3016; t < 3000 + rs::DropWatch::kRecentMs + 100; t += 16) w.step(t, gc, &held, &since);
        w.dropped();
        check(w.step(3000 + rs::DropWatch::kRecentMs + 120, gc, &held, &since) && held == 0 && since == 0, "no wait seen");
    }
    {
        rs::DropWatch w;  // another connection's first step is no wait
        w.step(1000, gc, &held, &since);
        w.dropped();
        check(w.step(60000, gc + 8, &held, &since) && held == 0, "a new client object does not count the time without one");
    }
    {
        rs::DropWatch w;  // short gaps are not waits
        w.step(1000, gc, &held, &since);
        w.dropped();
        check(w.step(1000 + rs::DropWatch::kStallMs - 1, gc, &held, &since) && held == 0, "under half a second is not a wait");
        rs::DropWatch x;
        x.dropped();
        x.world_stopped();
        check(!x.step(5000, gc, &held, &since), "a world that stopped takes its line with it");
    }
}

}  // namespace

int main() {
    sizes();
    lines();
    watch();
    std::printf(g_failed ? "receive_store_test: %d FAILED\n" : "receive_store_test: all passed\n", g_failed);
    return g_failed != 0;
}
