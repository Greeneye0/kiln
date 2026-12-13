// SPDX-License-Identifier: MIT
// kiln#251: the controller rumble's effects and motors (rumble_mix.h): mixing, ends, fades, stops, owners, what is sent.
#include <cstdio>
#include <cstdlib>

#include "../rumble_mix.h"

using namespace kui::rumble;

static int g_fails = 0, g_checks = 0;
#define CHECK(c)                                                                  \
    do {                                                                          \
        ++g_checks;                                                               \
        if (!(c)) {                                                               \
            ++g_fails;                                                            \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c);              \
        }                                                                         \
    } while (0)

static bool near(float a, float b) { return a - b < 1e-4f && b - a < 1e-4f; }

int main() {
    {  // one effect: on for its duration, off at its end
        Mix m;
        const uint64_t h = m.play(7, 0, 0.5f, 0.25f, 1000, 200, 0);
        CHECK(h != 0);
        CHECK(near(m.motors(0, 1000).low, 0.5f) && near(m.motors(0, 1000).high, 0.25f));
        CHECK(near(m.motors(0, 1199).low, 0.5f));
        CHECK(m.motors(0, 1200) == Motors{});
        CHECK(m.motors(1, 1000) == Motors{});  // another controller
        CHECK(m.next_change(1000, 25) == 1200);
        CHECK(m.playing(h, 1100) && !m.playing(h, 1200));
        m.expire(1200);
        CHECK(m.size() == 0);
        CHECK(m.next_change(1200, 25) == 0);
    }
    {  // mixing: each motor the strongest, never a sum; clamped to 0..1
        Mix m;
        m.play(1, 2, 0.3f, 0.9f, 0, 0, 0);
        m.play(2, 2, 0.8f, 0.1f, 0, 0, 0);
        m.play(3, 2, 5.f, -1.f, 0, 100, 0);
        CHECK(near(m.motors(2, 50).low, 1.f) && near(m.motors(2, 50).high, 0.9f));
        CHECK(near(m.motors(2, 150).low, 0.8f) && near(m.motors(2, 150).high, 0.9f));
        CHECK(m.count(2, 50) == 3 && m.count(2, 150) == 2);
        CHECK(m.next_change(0, 25) == 100);  // until-stopped effects never wake the timer
    }
    {  // fade: linear to 0 by the end, steps every step_ms
        Mix m;
        m.play(1, 0, 1.f, 0.5f, 0, 100, kFade);
        CHECK(near(m.motors(0, 0).low, 1.f));
        CHECK(near(m.motors(0, 50).low, 0.5f) && near(m.motors(0, 50).high, 0.25f));
        CHECK(near(m.motors(0, 75).low, 0.25f));
        CHECK(m.motors(0, 100) == Motors{});
        CHECK(m.next_change(10, 25) == 35);
        CHECK(m.next_change(90, 25) == 100);
    }
    {  // stop, stop_owner, owner 0 = everyone's
        Mix m;
        const uint64_t a = m.play(1, 0, 1.f, 1.f, 0, 0, 0);
        const uint64_t b = m.play(1, 1, 1.f, 1.f, 0, 0, 0);
        const uint64_t c = m.play(2, 0, 0.2f, 0.2f, 0, 0, 0);
        CHECK(a != b && b != c);
        CHECK(m.stop(a) == 0);
        CHECK(m.stop(a) == -1);  // twice: not playing
        CHECK(near(m.motors(0, 0).low, 0.2f));
        CHECK(m.stop_owner(1) == 1);
        CHECK(m.motors(1, 0) == Motors{});
        CHECK(m.stop_owner(0) == 1);
        CHECK(m.size() == 0);
        const uint64_t d = m.play(1, 0, 1.f, 1.f, 0, 0, 0);
        CHECK(d > c);  // never reused
    }
    {  // a controller out of range goes to 0 (the caller resolves KILN_UI_PAD_ACTIVE first)
        Mix m;
        m.play(1, 9, 1.f, 1.f, 0, 0, 0);
        CHECK(near(m.motors(0, 0).low, 1.f));
    }
    {  // what is sent: only changes, 0 not sent to a pad never touched, a failed send is retried
        Sent s;
        CHECK(!s.differs(0, {}));
        CHECK(s.differs(0, {0.5f, 0.f}));
        s.sent(0, {0.5f, 0.f}, true);
        CHECK(!s.differs(0, {0.5f, 0.f}));
        CHECK(!s.differs(0, {0.500001f, 0.f}));  // same XInput speed
        CHECK(s.any_running());
        CHECK(s.differs(0, {}));
        s.sent(0, {}, true);
        CHECK(!s.any_running());
        CHECK(!s.differs(0, {}));
        s.sent(1, {1.f, 1.f}, false);  // unplugged: failed
        CHECK(s.differs(1, {1.f, 1.f}));
        CHECK(s.differs(1, {}));
        s.sent(1, {}, false);
        CHECK(!s.differs(1, {}));  // 0 failed and 0 asked: nothing to stop
        CHECK(!s.differs(7, {1.f, 1.f}));
        s.sent(2, {1.f, 0.f}, true);
        s.sent(2, {.25f, 0.f}, false);
        s.sent(2, {}, false);
        CHECK(s.any_running() && s.differs(2, {}));
        s.sent(2, {}, true);
        CHECK(!s.any_running() && !s.differs(2, {}));
    }
    {  // a slot change while a pass can already write to its new owner
        Sent s;
        s.sent(2, {0.4f, 0.2f}, true);
        CHECK(!s.differs(2, {0.4f, 0.2f}));
        const auto previous = s.generation(2);
        s.forget(2);
        s.complete(2, previous, {0.4f, 0.2f}, true);  // the old slot's delayed write must not mask the new owner's first send
        CHECK(s.generation(2) != previous);
        CHECK(s.differs(2, {0.4f, 0.2f}));
        CHECK(s.differs(2, {})); // stop can race with notification of an already writable replacement
        s.sent(2, {}, true);
        CHECK(!s.differs(2, {}));
        CHECK(!s.any_running());
        CHECK(s.last(2) == Motors{});
        s.sent(2, {0.5f, 0.f}, true);
        s.forget(2);  // the mix reached the new occupant before the change notification
        CHECK(s.differs(2, {}));
        s.forget(2);
        CHECK(s.differs(2, {}));  // a second notification cannot erase the owed stop
        s.forget(0);
        CHECK(!s.differs(0, {}));  // still no output to a slot we never drove
        Sent fresh;
        const auto previous_fresh = fresh.generation(0);
        fresh.forget(0);
        fresh.complete(0, previous_fresh, {1.f, 0.f}, true);
        CHECK(fresh.differs(0, {}));  // no earlier send, only a late completion
        s.forget(9);  // out of range: nothing
    }
    CHECK(speed(0.f) == 0 && speed(1.f) == 65535 && speed(2.f) == 65535 && speed(-1.f) == 0 && speed(0.5f) == 32768);
    std::printf("rumble_mix: %d checks, %d failed\n", g_checks, g_fails);
    return g_fails ? 1 : 0;
}
