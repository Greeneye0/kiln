// SPDX-License-Identifier: MIT
// kiln.net's client: when the connection to the server counts as gone (host tests: tests/client_watch_test.cpp, run by
// tests/test-net-host.sh).
//
// The game's receive step toward the server (net.clientReceive) runs every frame on the game's main thread while it is
// connected, and kiln.net takes a silence of it while the client world keeps stepping for a closed connection (kSilentMs).
// The client world's Pre runs on that same thread, so anything that holds the thread (a joined world's first steps: Kiln's
// registries, the mods' content-ready callbacks; a long load) stops both: that silence is this game's, not the server's.
// KR-36MA (0.2.0-dev.33.4, a co-op client with 14 Kiln mods): the first world step after the join took 4 s; kiln.net took
// the server for gone at its end and connected again 70 ms later, on the same game connection. The content state the
// server had sent while the client was held went with the old link (ContentSync), the server never saw a leave and never
// sent it again, and its item remap sent that player every mod item as 0: an empty slot.
// So a Pre that comes a long while after the one before (kStallMs: the thread was held meanwhile) starts the silence over.
#pragma once
#include <atomic>
#include <cstdint>

namespace knet {

class ClientWatch {
public:
    static constexpr uint64_t kSilentMs = 3000;  // no receive step this long while the client world steps: the connection is gone
    static constexpr uint64_t kStallMs = 1000;   // a Pre this long after the one before: the game's thread was held meanwhile

    // The game's receive step toward the server ran (its main thread).
    void receive(uint64_t now) noexcept { hook_.store(now, std::memory_order_relaxed); }

    // The last client-world Pre's time (0: none yet, or none since the client world stopped).
    uint64_t last_pre() const noexcept { return pre_.load(std::memory_order_relaxed); }

    // The client world stops: the next world's first Pre comes after no Pre of its own (not after a held one).
    void world_stopped() noexcept { pre_.store(0, std::memory_order_relaxed); }

    // A client-world Pre at `now`; `connected`: kiln.net has the server connection up. True when that connection is to be
    // taken as closed now. `held` (optional) gets how long the thread was held before this Pre (0: it was not).
    bool pre(uint64_t now, bool connected, uint64_t* held = nullptr) noexcept {
        const uint64_t prev = pre_.exchange(now, std::memory_order_relaxed);
        if (held) *held = 0;
        if (prev != 0 && now > prev && now - prev > kStallMs) {
            if (held) *held = now - prev;
            // held: the receive step could not run either. The silence counts from this Pre (a receive that is newer stays).
            uint64_t h = hook_.load(std::memory_order_relaxed);
            while (h < now && !hook_.compare_exchange_weak(h, now, std::memory_order_relaxed)) {
            }
            return false;
        }
        const uint64_t h = hook_.load(std::memory_order_relaxed);
        return connected && now > h && now - h > kSilentMs;
    }

private:
    std::atomic<uint64_t> hook_{0}, pre_{0};
};

}  // namespace knet
