// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14, local hide and snapshot timing)
#pragma once
#include "services/kiln_render.h"
#include <atomic>
#include <mutex>

namespace kui::photo {
// The game recomputes both answers on its own workers. Never edit Hide, Invisible,
// camera state or an equipment entity. A worker that spent the whole lease inside
// next must still return the original answer even when a new photo has started.
// `ask`: the walk over the client's entities for a player without equipment runs at most this often, never each frame.
// A weapon drawn between two walks is a worker's own evidence, which counts at once.
constexpr uint64_t limit = 3000, fresh = 500, settle = 400, ask = 100;
constexpr uint32_t frames = 24;
inline std::atomic<uint64_t> generation{};
inline std::atomic<uint64_t> deadline_id{};
inline uint64_t active() { return generation.load(std::memory_order_acquire); }

struct Evidence {
    uint64_t body{}, first{}, equipment{}, breaks{};
    bool seen{}, armed{};
    static bool recent(uint64_t now, uint64_t time) { return now >= time && now - time <= fresh; }
};
class Workers {
    std::mutex mu;
    uint64_t started{};
    Evidence evidence{};
public:
    void publish(uint64_t id, uint64_t now) {
        std::lock_guard lock(mu);
        evidence = {};
        started = now;
        generation.store(id, std::memory_order_release);
    }
    void clear() {
        std::lock_guard lock(mu);
        generation.store(0, std::memory_order_release);
    }
    Evidence sample() {
        std::lock_guard lock(mu);
        return evidence;
    }
    bool observe(uint64_t id, bool weapon, uint64_t now) {
        if (!id) return false;
        std::lock_guard lock(mu);
        if (active() != id || now < started || now - started >= limit) return false;
        auto& e = evidence;
        if (weapon) {
            if (e.armed && !Evidence::recent(now, e.equipment)) ++e.breaks;
            e.armed = true;
            e.equipment = now;
        } else {
            if (!e.seen || !Evidence::recent(now, e.body)) {
                ++e.breaks;
                e.first = now;
            }
            e.seen = true;
            e.body = now;
        }
        return true;
    }
};
inline Workers workers;

// Protected by the texture lock. One sample per verified primary frame, even
// with nested/repeated AA calls. A gap between samples breaks continuity too.
struct Lease {
    KilnHandle handle{};
    uint64_t id{}, start{}, since{}, last{}, breaks{}, number{};
    uint64_t first_ready{}; // first recording whose command can use the current run
    uint64_t asked{}; // when no_equipment was last asked (0: never), and its answer
    uint32_t session{};
    bool has_frame{}, absent{};
    bool expired(uint64_t now) const { return now < start || now - start >= limit; }
    bool sample(KilnRenderPhoto& s, uint64_t now, uint64_t frame, Evidence e, bool absent, bool hide = true) {
        if (has_frame && frame <= number) return false;
        number = frame;
        has_frame = true;
        s.elapsed_ms = uint32_t(now - start);
        s.body = e.seen && Evidence::recent(now, e.body);
        s.equipment = e.armed && Evidence::recent(now, e.equipment);
        s.unequipped = absent && s.body && !s.equipment && now - e.first >= fresh;
        const bool ready = (!hide || (s.body && (s.equipment || s.unequipped))) && !expired(now);
        if (!ready || breaks != e.breaks || !Evidence::recent(now, last)) s.frames = s.ready_ms = 0;
        last = now;
        breaks = e.breaks;
        if (!ready) return false;
        if (!s.frames++) {
            since = now;
            first_ready = UINT64_MAX;
        }
        s.ready_ms = uint32_t(now - since);
        if (s.frames < frames || s.ready_ms < settle) return false;
        if (first_ready == UINT64_MAX) first_ready = frame;
        return true;
    }
    bool valid(const KilnRenderPhoto& s, uint64_t now, Evidence e, uint64_t frame) const {
        // The executor may lag several passes. A later run in this same request
        // must never qualify a command queued before the gap.
        return frame >= first_ready && frame <= number && !expired(now) &&
               s.frames >= frames && s.ready_ms >= settle && e.breaks == breaks &&
               Evidence::recent(now, last) && Evidence::recent(now, e.body) &&
               (s.unequipped || (s.equipment && Evidence::recent(now, e.equipment)));
    }
};

// Exactly one installer or remover, selected under the texture lock. The resident
// continuations run without that lock. Installation alone never authorizes a hide.
bool connect();
bool linked();
void disconnect();
bool no_equipment(uint32_t session);
void schedule(uint64_t delay);
} // namespace kui::photo
