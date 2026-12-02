// SPDX-License-Identifier: MIT
#include "../rider_teleport_permit.h"
#include "../rider_spawn_pad.h"

#include <cstdio>
#include <cstdlib>
#include <thread>

using namespace kw::rider_teleport;
constexpr size_t applied = 72;

void check(bool result, const char* test) {
    if (!result) {
        std::fprintf(stderr, "FAIL %s\n", test);
        std::exit(1);
    }
}

int main() {
    Packet candidate{};
    Packet other{};
    Permit permit;
    seal(candidate, 33, applied, 56, 73);
    check(candidate[applied] == 1 && other[applied] == 0, "new packet sealed; stock packet still usable");
    check(candidate[0] == 0 && candidate[56] == 0 && candidate[64] == 0 && !candidate[73],
          "private tag preserves raw geometry and selector flags");
    const auto copy = candidate;
    permit.publish(4, 20, 16, candidate.data(), candidate);
    check(!permit.claim(5, 20, 16, candidate.data()), "different world");
    check(!permit.claim(4, 21, 16, candidate.data()), "expired");
    check(!permit.claim(4, 20, 17, candidate.data()), "different entity");
    other = copy;
    check(!permit.claim(4, 20, 16, other.data()), "relocated bytes");
    candidate[3] ^= 1;
    check(!permit.claim(4, 20, 16, candidate.data()), "changed target");
    candidate = copy;
    bool claimed = false;
    std::thread worker([&] { claimed = permit.claim(4, 20, 16, candidate.data()); });
    worker.join();
    check(claimed && !permit.claim(4, 20, 16, candidate.data()), "one worker claim");
    check(candidate[applied] == 1, "claim leaves packet sealed until stock call");
    permit.publish(4, 22, 16, candidate.data(), candidate);
    permit.revoke();
    check(!permit.claim(4, 22, 16, candidate.data()), "revoked");
    constexpr int64_t unit = 1ll << 32;
    PadBytes pads{};
    const float first[] = {0.125f, 0.25f, 0, 0.5f, -0.375f, 0.75f};
    std::memcpy(pads.data() + 4, first, sizeof first);
    const float second[] = {2, 3, 4, 0, 0, 0};
    std::memcpy(pads.data() + 44, second, sizeof second);
    const Target center{3704 * unit, 905 * unit, 1171 * unit};
    Target target{};
    check(spawn_pad_target(16, center, pads, &target) &&
              target == Target{center[0] + 5 * unit / 8, center[1] - unit / 8, center[2] + 3 * unit / 4},
          "select and compose stock player pad 0");
    check(spawn_pad_target(17, center, pads, &target) &&
              target == Target{center[0] + 2 * unit, center[1] + 3 * unit, center[2] + 4 * unit},
          "select stock player pad 1");
    check(!spawn_pad_target(0, center, pads, &target), "no player id");
    pads[0] = 255;
    check(!spawn_pad_target(16, center, pads, &target), "unknown pad type");
    std::puts("PASS rider teleport sealed packet and single-step worker permit");
}
