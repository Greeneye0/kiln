// SPDX-License-Identifier: MIT
#include "../rider_teleport_permit.h"

#include <cstdio>
#include <cstdlib>
#include <thread>

using namespace kw::rider_teleport;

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
    seal(candidate, 33);
    check(candidate[kApplied] == 1 && other[kApplied] == 0, "new packet sealed; stock packet still usable");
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
    check(candidate[kApplied] == 1, "claim leaves packet sealed until stock call");
    permit.publish(4, 22, 16, candidate.data(), candidate);
    permit.revoke();
    check(!permit.claim(4, 22, 16, candidate.data()), "revoked");
    std::puts("PASS rider teleport sealed packet and single-step worker permit");
}
