// SPDX-License-Identifier: MIT
// kiln.client's aim mailbox (client_aim.h).
#include "client_aim.h"

#include <atomic>
#include <cmath>
#include <cstring>
#include <mutex>

namespace kiln::client_aim {
namespace {

struct Bytes {
    uint8_t position[kPositionBytes];
    uint8_t rotation[kRotationBytes];
    bool operator==(const Bytes& o) const { return std::memcmp(this, &o, sizeof *this) == 0; }
};

// The mailbox: under g_mu, which the publisher takes and the visit only tries (the input writer never waits).
std::mutex g_mu;
bool g_pending = false;
KilnClientAimPose g_pose{};
// The record Kiln wrote last (0: none since the last restore), its bytes before Kiln's first write there (the game's
// camera) and Kiln's own last bytes.
uintptr_t g_record = 0;
Bytes g_game{}, g_ours{};
// g_pending || g_record, readable without the lock: a visit with nothing to do returns at once.
std::atomic<bool> g_active{false};

std::atomic<uint64_t> g_visits{0}, g_written{0}, g_restored{0}, g_left{0}, g_stale{0}, g_faults{0}, g_skipped{0},
    g_last_generation{0};

void settle() { g_active.store(g_pending || g_record, std::memory_order_release); }

Bytes from_pose(const KilnClientAimPose& p) {
    Bytes b{};
    std::memcpy(b.position, p.position, sizeof b.position);
    std::memcpy(b.rotation, p.rotation, sizeof b.rotation);
    return b;
}

bool read(const building_input::Memory& m, uintptr_t record, const Layout& l, Bytes* out) {
    return m.read(m.ctx, out->position, record + l.position, kPositionBytes) &&
           m.read(m.ctx, out->rotation, record + l.rotation, kRotationBytes);
}

// Both parts or, when the second faults, the first put back as it was (`was`): never half a pose.
bool write(const building_input::Memory& m, uintptr_t record, const Layout& l, const Bytes& b, const Bytes& was) {
    if (!m.write(m.ctx, record + l.position, b.position, kPositionBytes)) return false;
    if (m.write(m.ctx, record + l.rotation, b.rotation, kRotationBytes)) return true;
    m.write(m.ctx, record + l.position, was.position, kPositionBytes);
    return false;
}

bool usable_rotation(const float q[4]) {
    double n = 0;
    for (int i = 0; i < 4; ++i) {
        if (!std::isfinite(q[i])) return false;
        n += static_cast<double>(q[i]) * q[i];
    }
    return n > 1e-6;  // a quaternion with no length orients nothing
}

}  // namespace

KilnResult publish(const KilnClientAimPose& pose, bool bound) {
    if (pose.size < sizeof(KilnClientAimPose) || !pose.session || !pose.generation || !usable_rotation(pose.rotation))
        return KILN_ERR_INVALID_ARGUMENT;
    if (!bound) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mu);
    g_pose = pose;
    g_pose.size = sizeof(KilnClientAimPose);
    g_pending = true;
    settle();
    return KILN_OK;
}

void clear(uint64_t generation) {
    std::lock_guard lock(g_mu);
    if (g_pending && (!generation || generation == g_pose.generation)) g_pending = false;
    settle();
}

void session_ended() {
    std::lock_guard lock(g_mu);
    g_pending = false;
    g_record = 0;
    settle();
}

void visit(uintptr_t record, uint32_t session, int64_t now_ns, const Layout& layout, const building_input::Memory& m) {
    if (!g_active.load(std::memory_order_acquire)) return;
    std::unique_lock lock(g_mu, std::try_to_lock);
    if (!lock.owns_lock()) {
        g_skipped.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    g_visits.fetch_add(1, std::memory_order_relaxed);
    // A pose of another session or past its window is never carried: dropped, and the record goes back below.
    if (g_pending && (g_pose.session != session || now_ns >= g_pose.valid_until_ns)) {
        g_pending = false;
        g_stale.fetch_add(1, std::memory_order_relaxed);
    }
    if (!record || !layout.position || !layout.rotation) {
        settle();
        return;
    }
    Bytes cur{};
    if (!read(m, record, layout, &cur)) {
        g_faults.fetch_add(1, std::memory_order_relaxed);
        settle();
        return;
    }
    // Kiln's own bytes still in this record: the writer skipped its camera stores (no camera object) since Kiln's last
    // write. Anything else is the game's camera of this frame (or another writer's).
    const bool ours_here = g_record == record && cur == g_ours;
    if (g_pending) {
        const Bytes next = from_pose(g_pose);
        if (!write(m, record, layout, next, cur)) {
            g_faults.fetch_add(1, std::memory_order_relaxed);
            settle();
            return;
        }
        if (!ours_here) g_game = cur;  // the game's own camera, kept for the restore
        g_record = record;
        g_ours = next;
        g_written.fetch_add(1, std::memory_order_relaxed);
        g_last_generation.store(g_pose.generation, std::memory_order_relaxed);
    } else if (g_record) {
        if (ours_here) {
            if (write(m, record, layout, g_game, cur)) g_restored.fetch_add(1, std::memory_order_relaxed);
            else g_faults.fetch_add(1, std::memory_order_relaxed);
        } else {
            g_left.fetch_add(1, std::memory_order_relaxed);
        }
        g_record = 0;
    }
    settle();
}

void stats(KilnClientAimStats* out) {
    if (!out || out->size < 2 * sizeof(uint32_t)) return;
    KilnClientAimStats s{};
    s.size = out->size < sizeof s ? out->size : static_cast<uint32_t>(sizeof s);
    s.visits = g_visits.load(std::memory_order_relaxed);
    s.written = g_written.load(std::memory_order_relaxed);
    s.restored = g_restored.load(std::memory_order_relaxed);
    s.left = g_left.load(std::memory_order_relaxed);
    s.stale = g_stale.load(std::memory_order_relaxed);
    s.faults = g_faults.load(std::memory_order_relaxed);
    s.skipped = g_skipped.load(std::memory_order_relaxed);
    s.last_generation = g_last_generation.load(std::memory_order_relaxed);
    std::memcpy(out, &s, s.size);
}

void reset_for_tests() {
    std::lock_guard lock(g_mu);
    g_pending = false;
    g_pose = {};
    g_record = 0;
    g_game = g_ours = {};
    settle();
    for (auto* c : {&g_visits, &g_written, &g_restored, &g_left, &g_stale, &g_faults, &g_skipped, &g_last_generation})
        c->store(0, std::memory_order_relaxed);
}

}  // namespace kiln::client_aim
