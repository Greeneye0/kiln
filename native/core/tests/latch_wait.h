// SPDX-License-Identifier: MIT
#pragma once
#include <latch>

// latch.wait(), then one more acquire load compiled here. libstdc++ 16 can make the load that ends a wait inside
// libstdc++.so, which ThreadSanitizer does not instrument: it then misses the hand-over and reports what the latch
// orders as a race. try_wait() is that load, inline; the latch is still what orders the two threads.
inline void wait_seen(const std::latch& latch) {
    latch.wait();
    while (!latch.try_wait()) {}
}
