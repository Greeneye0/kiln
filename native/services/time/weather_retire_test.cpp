// SPDX-License-Identifier: MIT
// The client thread can retire an owner after the server took the batch, or inside a callback. Joining it here
// forces those orders, and would deadlock if the observer waited for either the game's call or a mod's callback.
#define KILN_TIME_HOST_TEST
#include "time.cpp"
#include <cassert>
#include <thread>

namespace kiln::worldstate {
struct Gate {
    std::vector<KilnGateResult> results;
    void complete(uint64_t ticket, const KilnGateResult* r) {
        assert(ticket && ticket == r->ticket);
        results.push_back(*r);
    }
};
Gate& hub() { static Gate gate; return gate; }
}

namespace {
#include "weather_queue.h"
LocalClock g_local_time;
void KILN_CALL on_owner_retiring(KilnOwner, void*);
void gate_weather_done(const WeatherOp&, const KilnTimeWeatherResult&);
constexpr KilnOwner kept = 1, waiting = 2, taken = 3, delivering = 4;
std::vector<uint64_t> ran, called;
void retire(KilnOwner owner) { std::thread(on_owner_retiring, owner, nullptr).join(); }
void logf(int32_t, const char*, ...) {}
void note_layers(uint8_t*, uint8_t*, int64_t, int, bool, bool, KilnOwner = 0, bool = false) {}
bool read_layer_states(uint8_t*, uint8_t*, int32_t*, uint32_t*, uint32_t*) { return false; }
void gate_weather_note(const WeatherOp&, int32_t, int32_t) {}
bool run_weather_op(uint8_t*, uint8_t*, int64_t, const WeatherOp& op, KilnTimeWeatherResult*, char*, size_t, uint32_t*) {
    ran.push_back(op.ticket);
    if (op.ticket == 1) retire(taken);
    return true;
}
int roll_held(uint8_t*, uint8_t*, int64_t, uint64_t forced, const int16_t* from) {
    assert(reroll_due(forced, 0, from, 2) && effective_hold(0) == 1);
    return 0;
}
bool guarded_weather_done(KilnTimeWeatherDoneFn fn, const KilnTimeWeatherResult* r, void* user) {
    fn(r, user);
    return true;
}
void KILN_CALL done(const KilnTimeWeatherResult* r, void*) {
    called.push_back(r->ticket);
    if (r->ticket == 6) retire(delivering);
}
#include "weather_update.h"
void queue(uint64_t id, KilnOwner owner, bool gate = false) {
    WeatherOp op{};
    op.ticket = id;
    op.owner = owner;
    op.gate = gate;
    op.gate_ticket = gate ? id : 0;
    op.done = gate ? nullptr : &done;
    assert(g_wq.push(op) == KILN_OK);
}
}

int main() {
    clear_holds();
    weather_hold_set(0, kept, 1, 1);
    weather_hold_set(0, taken, 2, 2);
    queue(1, kept);
    queue(2, waiting, true);
    queue(3, taken, true);
    queue(4, taken);
    queue(5, kept);
    queue(6, delivering);
    queue(7, delivering);
    queue(8, kept, true);
    queue(9, waiting);
    retire(waiting);
    weather_before_roll(nullptr, nullptr, 0);
    const auto& results = kiln::worldstate::hub().results;
    assert(results.empty() && called.empty());
    weather_pre(1);
    weather_pre(2);
    assert((ran == std::vector<uint64_t>{1, 5, 6, 7, 8}));
    assert((called == std::vector<uint64_t>{1, 5, 6}));
    assert(results.size() == 3);
    assert(results[0].ticket == 2 && results[0].outcome == KILN_GATE_DROPPED);
    assert(results[1].ticket == 3 && results[1].outcome == KILN_GATE_DROPPED);
    assert(results[2].ticket == 8 && results[2].outcome == KILN_GATE_APPLIED);
    std::puts("PASS weather retirement, callback order, holds and Gate completions");
}
