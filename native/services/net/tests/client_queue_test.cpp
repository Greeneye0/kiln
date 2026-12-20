// SPDX-License-Identifier: MIT
// What kiln.net's client role tells its subscribers about the server connection, without the game (client_queue.h): the order
// of a connection's UP, frames and DOWN when it ends while frames wait, and when another one opens before anything was
// delivered. Run under ASan/UBSan by test-net-host.sh.
#include "../client_queue.h"

#include <cstdio>
#include <string>

namespace {
int failures = 0;
void check(bool ok, const std::string& why) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", why.c_str());
    failures += !ok;
}

struct Client {  // net.cpp's client_deliver
    knet::ClientQueue q{8, 64};
    std::string told;
    bool frame(const std::string& s) { return q.push(reinterpret_cast<const uint8_t*>(s.data()), s.size()); }
    std::string deliver() {
        told.clear();
        for (const auto& t : q.take()) {
            if (t.up) told += "UP ";
            for (const auto& f : t.frames) told += std::string(f.begin(), f.end()) + " ";
            if (t.down) told += "DOWN ";
        }
        return told;
    }
};

void test_order() {
    Client c;
    check(c.deliver().empty(), "nothing happened: nothing to tell");
    c.q.opened();
    c.frame("welcome");
    check(c.deliver() == "UP welcome ", "a new connection: its UP, then its frames (" + c.told + ")");
    c.frame("a");
    c.frame("b");
    check(c.deliver() == "a b ", "frames in the order they came (" + c.told + ")");

    // The game ends the world in the receive step that read the leave save's data: no Pre comes after it.
    c.frame("leave-save");
    c.q.closed();
    check(c.deliver() == "leave-save DOWN ", "frames that wait at the close come before the DOWN (" + c.told + ")");
    check(c.deliver().empty(), "and only once");
}

void test_reconnect_before_a_delivery() {
    Client c;
    c.q.opened();
    c.deliver();
    c.frame("old");
    c.q.closed();
    c.q.opened();
    c.frame("new");
    check(c.deliver() == "old DOWN UP new ", "no frame of the old connection after the new one's UP, and the new one stays up (" + c.told + ")");
    c.q.closed();
    c.q.opened();
    c.q.closed();
    check(c.deliver() == "DOWN UP DOWN ", "a connection that came and went (" + c.told + ")");
}

void test_bounds() {
    Client c;
    c.q.opened();
    for (int i = 0; i < 8; ++i) check(c.frame("x"), "frame " + std::to_string(i + 1) + " of 8 waits");
    check(!c.frame("x"), "the ninth is refused");
    c.q.closed();
    c.q.opened();
    check(!c.frame("x"), "an ended connection's waiting frames still count");
    c.deliver();
    check(c.frame(std::string(60, 'y')), "after a delivery there is room again");
    check(!c.frame("12345"), "over the byte bound");
    check(c.frame("1234"), "up to the byte bound");
}
}  // namespace

int main() {
    test_order();
    test_reconnect_before_a_delivery();
    test_bounds();
    std::printf("client_queue_test: %d failure(s)\n", failures);
    return failures ? 1 : 0;
}
