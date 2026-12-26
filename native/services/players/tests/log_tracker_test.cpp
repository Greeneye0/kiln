// SPDX-License-Identifier: MIT
// The Steam id each player gets from the game log (kiln#465): a connection that ends before its player is added must
// not hand its id to the next player, and people joining at the same moment must not swap theirs.
//   log_tracker_test <players-test fixtures dir>
#include "../log_tracker.h"
#include <cstdio>
#include <fstream>
#include <string>
#include <vector>
using kiln::players::LogEvent;
using kiln::players::LogTracker;

static int failed = 0;
static void is(const char* what, uint64_t got, uint64_t want) {
    if (got == want) return;
    ++failed;
    std::printf("FAIL %s: got %llu, want %llu\n", what, static_cast<unsigned long long>(got),
                static_cast<unsigned long long>(want));
}

struct Log {
    LogTracker t;
    std::vector<LogEvent> events;
    void line(const std::string& l) { t.feed(l, events); }
    static std::string h(uint32_t index, uint32_t gen) { return std::to_string(index) + "(" + std::to_string(gen) + ")"; }
    // The lines of one connection, in the game's order.
    void connect(uint32_t peer, uint32_t gen, uint64_t id) {
        line("[online] Session accepted with peer (steamid:" + std::to_string(id) + ")");
        line("[online] Added peer " + h(peer, gen) + " (steamid:" + std::to_string(id) + ")");
        line("[online] Begin auth session with peer " + h(peer, gen));
    }
    void authenticated(uint64_t id) { line("[online] Client '" + std::to_string(id) + "' authenticated by steam"); }
    void lookup(uint32_t peer, uint32_t gen) {
        line("[session] Unable to find machine for peer " + h(peer, gen) + ".");
        line("[session] Unable to find machine for peer " + h(peer, gen) + ".");
    }
    void add(uint32_t slot, uint32_t gen, uint32_t machine) {
        line("[session] Add remote machine index " + std::to_string(machine) + " (id: 3282338659).");
        line("[SessionPlayer] started transition from 'Free' to 'Remote_InSession' (current='<invalid>')!");
        line("[session] Remote player added. Player handle: " + h(slot, gen));
    }
    void login(uint32_t slot, uint32_t gen, uint32_t machine, const char* name) {
        line("[server] Machine '" + std::to_string(machine) + "': Player '" + h(slot, gen) + "' logged in");
        line(std::string("[server] Player '") + name + "' logged in with Permissions:\n\t - CanEditBase\n");
    }
    void drop(uint32_t peer, uint32_t gen) {
        line("[online] Disconnecting peer " + h(peer, gen));
        line("[online] Removed peer " + h(peer, gen));
    }
    void leave(uint32_t slot, uint32_t gen, uint32_t peer, uint32_t peer_gen, const char* name) {
        line(std::string("[server] Remove Entity for Player '") + name + "'");
        line(std::string("[server] Remove Player '") + name + "'");
        drop(peer, peer_gen);
        line("[session] Player removed. Player handle: " + h(slot, gen));
    }
    void join(uint32_t peer, uint32_t peer_gen, uint32_t slot, uint32_t gen, uint32_t machine, uint64_t id, const char* name) {
        connect(peer, peer_gen, id);
        authenticated(id);
        lookup(peer, peer_gen);
        add(slot, gen, machine);
        is((std::string(name) + " when added").c_str(), t.slot(slot).steam_id, id);
        login(slot, gen, machine, name);
        is((std::string(name) + " in game").c_str(), t.slot(slot).steam_id, id);
    }
};

constexpr uint64_t A = 76561198000000001, B = 76561198000000002, C = 76561198000000003, D = 76561198000000004,
                   E = 76561198000000005;

// The reporter's day: two players in game, a third connection refused after Steam had accepted it, then more joins.
static void refused_connection() {
    Log g;
    g.join(0, 1, 0, 0, 1, A, "P1");
    g.join(1, 1, 1, 1, 2, B, "P2");
    g.connect(2, 1, C);
    g.authenticated(C);
    g.lookup(2, 1);
    g.drop(2, 1);
    g.join(2, 2, 2, 2, 3, D, "P3");
    g.leave(1, 1, 1, 1, "P2");
    g.leave(2, 2, 2, 2, "P3");
    g.leave(0, 0, 0, 1, "P1");
    g.join(0, 2, 0, 3, 1, A, "P1");
    g.leave(0, 3, 0, 2, "P1");
    for (uint32_t i = 3; i < 7; ++i) {  // refused four times with nobody in game
        g.connect(0, i, B);
        g.authenticated(B);
        g.lookup(0, i);
        g.drop(0, i);
    }
    g.join(0, 7, 0, 4, 1, B, "P2");
    g.join(1, 2, 1, 5, 2, E, "P4");
}

// Dropped before the game even looked for its machine.
static void dropped_right_after_steam() {
    Log g;
    g.join(0, 1, 0, 0, 1, A, "P1");
    g.connect(1, 1, C);
    g.authenticated(C);
    g.drop(1, 1);
    g.join(1, 2, 1, 1, 2, B, "P2");
}

// Steam answers in one order, the game adds the players in the other.
static void two_at_once() {
    Log g;
    g.connect(0, 1, A);
    g.connect(1, 1, B);
    g.authenticated(A);
    g.authenticated(B);
    g.lookup(1, 1);
    g.add(0, 0, 1);
    g.lookup(0, 1);
    g.add(1, 1, 2);
    is("the second connection, added first", g.t.slot(0).steam_id, B);
    is("the first connection, added second", g.t.slot(1).steam_id, A);
    g.login(1, 1, 2, "P1");
    g.login(0, 0, 1, "P2");
    is("P2 in game", g.t.slot(0).steam_id, B);
    is("P1 in game", g.t.slot(1).steam_id, A);
    g.join(2, 1, 2, 2, 3, C, "P3");
}

// Somebody is refused while another person is between Steam's answer and the game.
static void refused_beside_a_join() {
    Log g;
    g.connect(0, 1, A);
    g.connect(1, 1, B);
    g.authenticated(A);
    g.authenticated(B);
    g.lookup(0, 1);
    g.lookup(1, 1);
    g.drop(0, 1);
    g.lookup(1, 1);
    g.add(0, 0, 1);
    is("the one who got in", g.t.slot(0).steam_id, B);
}

// Back on a new connection before the old one is closed.
static void back_before_the_old_connection_ends() {
    Log g;
    g.join(0, 1, 0, 0, 1, A, "P1");
    g.connect(1, 1, A);
    g.authenticated(A);
    g.leave(0, 0, 0, 1, "P1");
    g.lookup(1, 1);
    g.add(0, 1, 1);
    is("the same person on the new connection", g.t.slot(0).steam_id, A);
}

// A connection whose Steam id the log never gave: no id at all, not somebody else's.
static void unknown_connection() {
    Log g;
    g.connect(0, 1, A);
    g.authenticated(A);
    g.lookup(5, 1);
    g.add(0, 0, 1);
    is("a connection without a Steam id", g.t.slot(0).steam_id, 0);
    g.lookup(0, 1);
    g.add(1, 1, 2);
    is("the one with an id beside it", g.t.slot(1).steam_id, A);
}

// Without the machine line the ids go by order, and a dropped connection's is still taken out.
static void without_the_machine_line() {
    Log g;
    g.connect(0, 1, C);
    g.authenticated(C);
    g.drop(0, 1);
    g.connect(0, 2, A);
    g.authenticated(A);
    g.add(0, 0, 1);
    is("the next one by order", g.t.slot(0).steam_id, A);
    g.connect(1, 1, B);
    g.drop(1, 1);
    g.add(1, 1, 2);
    is("nobody left to take it from", g.t.slot(1).steam_id, 0);
}

// Real log files: every "Remote player added" gets the id of the newest "Added peer" line above it.
static void fixture(const std::string& path) {
    std::ifstream f(path);
    if (!f) {
        ++failed;
        std::printf("FAIL cannot read %s\n", path.c_str());
        return;
    }
    Log g;
    std::string l;
    uint64_t last = 0;
    int added = 0;
    while (std::getline(f, l)) {
        g.line(l);
        if (const size_t p = l.find("[online] Added peer "); p != std::string::npos) last = std::stoull(l.substr(l.find("steamid:") + 8));
        if (const size_t p = l.find("Remote player added. Player handle: "); p != std::string::npos) {
            uint32_t slot = 0;
            if (!kiln::players::parse_handle(std::string_view(l).substr(p + 36), &slot)) ++failed;
            is(path.c_str(), g.t.slot(slot).steam_id, last);
            ++added;
        }
    }
    if (!added) {
        ++failed;
        std::printf("FAIL %s: no join in it\n", path.c_str());
    }
}

int main(int argc, char** argv) {
    if (argc != 2) return 2;
    refused_connection();
    dropped_right_after_steam();
    two_at_once();
    refused_beside_a_join();
    back_before_the_old_connection_ends();
    unknown_connection();
    without_the_machine_line();
    for (const char* name : {"join-leave.log", "slot-reuse.log"}) fixture(std::string(argv[1]) + "/" + name);
    if (failed) return 1;
    std::puts("log_tracker_test: ok");
}
