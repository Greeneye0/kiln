// SPDX-License-Identifier: MIT
// trigger_mix.h (kiln#401): the bytes and ranges of the effects, which effect plays, end times, owners.
#include <cstdio>
#include <cstdlib>

#include "../trigger_mix.h"

using namespace kui::trigger;

static int g_fails = 0, g_checks = 0;
#define CHECK(c)                                                                  \
    do {                                                                          \
        ++g_checks;                                                               \
        if (!(c)) {                                                               \
            ++g_fails;                                                            \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c);              \
        }                                                                         \
    } while (0)

static const Bytes kPush = *resistance(0, 1), kWeapon = *weapon(2, 5, 4), kShake = *vibration(0, 2, 30);

static uint64_t play(Mix& mix, uint64_t owner, uint32_t slot, Side side, const Bytes& bytes, uint64_t now, uint32_t duration) {
    KilnUiTrigger request{};
    request.size = sizeof request;
    request.controller = slot;
    request.trigger = static_cast<uint32_t>(side);
    request.duration_ms = duration;
    return mix.play(owner, request, bytes, now, 1);
}

// The bytes, worked out by hand.
static void bytes() {
    CHECK(off() == (Bytes{0x05}));
    // all 10 zones, strength 8: ten zone bits, thirty strength bits
    CHECK(resistance(0, 8) == (Bytes{0x21, 0xFF, 0x03, 0xFF, 0xFF, 0xFF, 0x3F}));
    CHECK(resistance(0, 1) == (Bytes{0x21, 0xFF, 0x03}));
    // zones 8 and 9, strength 3: 2 at bits 24 and 27
    CHECK(resistance(8, 3) == (Bytes{0x21, 0x00, 0x03, 0x00, 0x00, 0x00, 0x12}));
    // strength 4 from zone 3 on: 3 at bits 9, 12, .. 27, so the pattern crosses the bytes
    CHECK(resistance(3, 4) == (Bytes{0x21, 0xF8, 0x03, 0x00, 0xB6, 0x6D, 0x1B}));
    CHECK(weapon(2, 5, 8) == (Bytes{0x25, 0x24, 0x00, 0x07}));
    CHECK(weapon(7, 8, 1) == (Bytes{0x25, 0x80, 0x01, 0x00}));
    // zone 9 only, strength 5: 4 at bit 27
    CHECK(vibration(9, 5, 40) == (Bytes{0x26, 0x00, 0x02, 0x00, 0x00, 0x00, 0x20, 0x00, 0x00, 40}));
    CHECK(vibration(0, 1, 255) == (Bytes{0x26, 0xFF, 0x03, 0, 0, 0, 0, 0, 0, 255}));
}

// Values outside their range are refused.
static void refused_values() {
    CHECK(resistance(9, 1) && !resistance(10, 1) && !resistance(0, 0) && !resistance(0, 9));
    CHECK(weapon(2, 3, 1) && weapon(2, 8, 8));
    CHECK(weapon(0, 9, 1) == (Bytes{0x25, 0x01, 0x02, 0}));
    CHECK(weapon(1, 5, 1) && weapon(8, 9, 1));
    CHECK(!weapon(5, 5, 1) && !weapon(5, 4, 1) && !weapon(7, 10, 1));
    CHECK(!weapon(2, 5, 0) && !weapon(2, 5, 9));
    CHECK(vibration(9, 8, 1) && !vibration(10, 1, 1) && !vibration(0, 0, 1) && !vibration(0, 9, 1));
    CHECK(!vibration(0, 1, 0) && !vibration(0, 1, 256));
}

// The newest effect plays. When it ends or is stopped, the one before it plays again. Each trigger is separate.
static void newest_plays() {
    Mix m;
    play(m, 1, 0, Side::R2, kPush, 1000, 0);
    CHECK(m.effect(0, Side::R2, 1000) == kPush);
    CHECK(!m.effect(0, Side::L2, 1000) && !m.effect(1, Side::R2, 1000));
    play(m, 2, 0, Side::R2, kWeapon, 1000, 100);
    const uint64_t h = play(m, 1, 0, Side::R2, kShake, 1010, 0);
    CHECK(m.effect(0, Side::R2, 1010) == kShake && m.count(0, 1010) == 3);
    CHECK(m.stop(h) && !m.stop(h) && !m.stop(0));
    CHECK(m.effect(0, Side::R2, 1099) == kWeapon);
    CHECK(m.effect(0, Side::R2, 1100) == kPush && m.count(0, 1100) == 1);
}

// Stopping an older effect does not change the effect that plays, and the stopped effect does not play later.
static void stop_covered() {
    Mix m;
    const uint64_t covered = play(m, 1, 0, Side::R2, kPush, 0, 0);
    play(m, 2, 0, Side::R2, kShake, 0, 0);
    const uint64_t top = play(m, 3, 0, Side::R2, kWeapon, 0, 100);
    CHECK(covered && top && covered != top);
    CHECK(m.stop(covered) && m.effect(0, Side::R2, 99) == kWeapon);
    CHECK(m.stop_owner(2) == 1 && m.effect(0, Side::R2, 99) == kWeapon);
    CHECK(!m.effect(0, Side::R2, 100));
    m.expire(100);
    const uint64_t next = play(m, 1, 0, Side::R2, kPush, 100, 0);
    CHECK(next != covered && next != top);  // a handle is never used again
}

// An effect that ended while a newer one covered it does not come back.
static void covered_effect_ends() {
    Mix m;
    play(m, 1, 0, Side::L2, kPush, 0, 50);
    play(m, 1, 0, Side::L2, kWeapon, 0, 100);
    CHECK(m.effect(0, Side::L2, 99) == kWeapon);
    CHECK(!m.effect(0, Side::L2, 100));
}

// The next end time, and which effects expire() removes.
static void end_times() {
    Mix m;
    CHECK(m.next_end() == 0);
    const uint64_t until_stopped = play(m, 1, 0, Side::L2, kPush, 1000, 0);
    CHECK(m.next_end() == 0);
    const uint64_t late = play(m, 1, 0, Side::R2, kPush, 1000, 200);
    const uint64_t soon = play(m, 1, 1, Side::R2, kPush, 1000, 67);
    CHECK(m.next_end() == 1067);
    CHECK(m.get(soon, 1066) && m.get(soon, 1066)->controller == 1 && !m.get(soon, 1067));
    m.expire(1066);
    CHECK(m.next_end() == 1067);
    m.expire(1067);
    CHECK(!m.stop(soon) && m.next_end() == 1200);
    m.expire(1200);
    CHECK(m.next_end() == 0 && !m.stop(late) && m.stop(until_stopped));
}

// stop_owner ends the effects of one mod, and those of another mod play again. Owner 0 ends all effects.
static void owners() {
    Mix m;
    play(m, 1, 0, Side::R2, kPush, 0, 0);
    play(m, 2, 0, Side::R2, kWeapon, 0, 0);
    play(m, 2, 3, Side::L2, kShake, 0, 0);
    CHECK(m.stop_owner(2) == 2 && m.stop_owner(2) == 0);
    CHECK(m.effect(0, Side::R2, 0) == kPush && !m.effect(3, Side::L2, 0));
    play(m, 3, 1, Side::L2, kShake, 0, 0);
    CHECK(m.stop_owner(0) == 2 && !m.effect(0, Side::R2, 0) && !m.effect(1, Side::L2, 0));
}

// Only a change is sent. The next send is due after a failed send, after a change of controller while an effect played, and
// after a successful send if the controller of the slot changed during it.
static void sent() {
    Sent s;
    const Triggers none{}, on{kPush, std::nullopt};
    CHECK(!s.differs(0, none) && s.differs(0, on) && !s.any_playing());
    s.complete(0, s.generation(0), on, true);
    CHECK(!s.differs(0, on) && s.differs(0, none) && s.any_playing() && !s.differs(1, none));
    s.complete(0, s.generation(0), none, false);
    CHECK(s.differs(0, none) && s.any_playing());
    s.complete(0, s.generation(0), none, true);
    CHECK(!s.differs(0, none) && !s.any_playing());
    const uint64_t before = s.generation(0);
    s.forget(0);
    CHECK(!s.differs(0, none));  // no effect was playing, so nothing has to be released
    s.complete(0, before, on, true);  // sent while the controller changed
    CHECK(s.differs(0, none) && s.differs(0, on) && s.any_playing());
    s.complete(0, s.generation(0), on, true);
    s.forget(0);
    CHECK(s.differs(0, none) && s.differs(0, on) && s.any_playing());  // an effect was playing: it must be released or sent again
}

int main() {
    bytes();
    refused_values();
    newest_plays();
    stop_covered();
    covered_effect_ends();
    end_times();
    owners();
    sent();
    std::printf("trigger_mix: %d checks, %d failed\n", g_checks, g_fails);
    return g_fails ? EXIT_FAILURE : EXIT_SUCCESS;
}
