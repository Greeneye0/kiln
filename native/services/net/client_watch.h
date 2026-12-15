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
// So a Pre that comes a long while after this thread was last seen (kStallMs since the Pre or the receive step before it:
// the thread was held meanwhile) starts the silence over. A world's first Pre counts from the last receive step, so a hold
// in that very step is seen too. Upper bound: kMaxSilentMs with no receive step at all closes the connection however the
// time went (a server that is gone while every step comes late, or one hold that long).
#pragma once
#include <atomic>
#include <cstdint>

namespace knet {

class ClientWatch {
public:
    static constexpr uint64_t kSilentMs = 3000;      // no receive step this long while the client world steps: the connection is gone
    static constexpr uint64_t kStallMs = 1000;       // a Pre this long after the thread was last seen: the game's thread was held meanwhile
    static constexpr uint64_t kMaxSilentMs = 30000;  // no receive step this long: gone, held thread or not (the upper bound)

    // The game's receive step toward the server ran (its main thread).
    void receive(uint64_t now) noexcept {
        hook_.store(now, std::memory_order_relaxed);
        last_.store(now, std::memory_order_relaxed);
    }

    // The last client-world Pre's time (0: none yet, or none since the client world stopped).
    uint64_t last_pre() const noexcept { return pre_.load(std::memory_order_relaxed); }

    // How long the receive step has not run at `now` (a hold not discounted; 0 when it ran at or after `now`).
    uint64_t silence(uint64_t now) const noexcept {
        const uint64_t last = last_.load(std::memory_order_relaxed);
        return now > last ? now - last : 0;
    }

    // The client world stops: the next world's first Pre comes after no Pre of its own (only the receive steps count before it).
    void world_stopped() noexcept { pre_.store(0, std::memory_order_relaxed); }

    // A client-world Pre at `now`; `connected`: kiln.net has the server connection up. True when that connection is to be
    // taken as closed now. `held` (optional) gets how long the thread was held before this Pre (0: it was not).
    bool pre(uint64_t now, bool connected, uint64_t* held = nullptr) noexcept {
        const uint64_t prev = pre_.exchange(now, std::memory_order_relaxed);
        const uint64_t last = last_.load(std::memory_order_relaxed);
        const uint64_t seen = prev > last ? prev : last;  // this thread's last step Kiln saw: a Pre or a receive step
        const bool too_long = connected && silence(now) > kMaxSilentMs;
        if (held) *held = 0;
        if (seen != 0 && now > seen && now - seen > kStallMs) {
            if (held) *held = now - seen;
            // held: the receive step could not run either. The silence counts from this Pre (a receive that is newer stays).
            uint64_t h = hook_.load(std::memory_order_relaxed);
            while (h < now && !hook_.compare_exchange_weak(h, now, std::memory_order_relaxed)) {
            }
            return too_long;
        }
        const uint64_t h = hook_.load(std::memory_order_relaxed);
        return too_long || (connected && now > h && now - h > kSilentMs);
    }

private:
    // hook_: the receive step's time, moved up to a held Pre's (the 3 s silence counts from it); last_: the receive step's
    // own time, never moved (the upper bound counts from it)
    std::atomic<uint64_t> hook_{0}, last_{0}, pre_{0};
};

}  // namespace knet
