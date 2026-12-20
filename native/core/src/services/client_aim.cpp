// SPDX-License-Identifier: MIT
// gate: binder localPlayer (kiln.client's aim mailbox, client_aim.h: the input camera in the local player's ClientPlayerInput)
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
KilnClientAimPose g_pose{};
KilnEntity g_player = 0;
std::atomic<uint64_t> g_pending{0};  // generation, also checked at message copy without taking the publisher's lock

// Main thread only (writer, message copy, world stop). A remembered address is never dereferenced on its own.
building_input::Observation g_last{};
uint64_t g_generation = 0;
int64_t g_until = 0;
Bytes g_game{}, g_ours{};

std::atomic<uint64_t> g_visits{0}, g_written{0}, g_restored{0}, g_left{0}, g_stale{0}, g_faults{0}, g_skipped{0},
    g_last_generation{0}, g_confirmed{0}, g_failed{0};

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

// guard::copy uses forward movsb, so even a faulting copy can have written a prefix. Only undo a prefix
// of our own write. Keep its exact bytes for a later guarded retry if the rollback itself faults.
bool prefix_of(const Bytes& cur, const Bytes& target, const Bytes& before) {
    const auto* c = reinterpret_cast<const uint8_t*>(&cur);
    const auto* t = reinterpret_cast<const uint8_t*>(&target);
    const auto* b = reinterpret_cast<const uint8_t*>(&before);
    size_t n = 0;
    while (n < sizeof cur && c[n] == t[n]) ++n;
    return std::memcmp(c + n, b + n, sizeof cur - n) == 0;
}

bool copy(const building_input::Memory& m, uintptr_t record, const Layout& l, const Bytes& b, const Bytes& cur) {
    return (!std::memcmp(cur.position, b.position, kPositionBytes) || m.write(m.ctx, record + l.position, b.position, kPositionBytes)) &&
           (!std::memcmp(cur.rotation, b.rotation, kRotationBytes) || m.write(m.ctx, record + l.rotation, b.rotation, kRotationBytes));
}

bool same_record(const building_input::Observation& v) {
    return g_last.record && g_last.record == v.record && g_last.entity == v.entity && g_last.session == v.session;
}

void restore(const building_input::Observation& v, const Layout& layout, const building_input::Memory& m, const Bytes& cur) {
    if (!(cur == g_ours)) {
        ++g_left;
    } else if (!copy(m, v.record, layout, g_game, cur)) {
        ++g_faults;
        Bytes after{};
        if (read(m, v.record, layout, &after) && prefix_of(after, g_game, cur) && !copy(m, v.record, layout, cur, after)) {
            Bytes partial{};
            if (read(m, v.record, layout, &partial) && prefix_of(partial, cur, after)) g_ours = partial;
        }
        g_generation = 0;  // unfinished restore, never confirm this as a new input
        return;
    } else {
        ++g_restored;
    }
    g_last = {};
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

KilnResult publish(const KilnClientAimPose& pose, bool bound, KilnEntity player) {
    if (pose.size < sizeof(KilnClientAimPose) || !pose.session || !pose.generation || !usable_rotation(pose.rotation))
        return KILN_ERR_INVALID_ARGUMENT;
    if (!bound || !player) return KILN_ERR_UNAVAILABLE;
    std::lock_guard lock(g_mu);
    g_pose = pose;
    g_pose.size = sizeof(KilnClientAimPose);
    g_player = player;
    g_pending.store(pose.generation, std::memory_order_release);
    return KILN_OK;
}

void clear(uint64_t generation) {
    std::lock_guard lock(g_mu);
    if (!generation || generation == g_pose.generation) g_pending.store(0, std::memory_order_release);
}

void session_ended() {
    g_pending.store(0, std::memory_order_release);  // unconditional withdrawal, also on the nonblocking writer path
    g_last = {};
    g_confirmed = g_failed = 0;
}

void visit(const building_input::Observation& v, int64_t now_ns, const Layout& layout, const building_input::Memory& m) {
    if (!g_pending.load(std::memory_order_acquire) && !g_last.record) return;
    if (!v.record || !v.entity || !v.session || !layout.position || !layout.rotation) return;
    ++g_visits;
    if (!same_record(v)) g_last = {};
    KilnClientAimPose pose{};
    {
        std::unique_lock lock(g_mu, std::try_to_lock);
        if (!lock.owns_lock()) {
            ++g_skipped;
        } else if (g_pending.load(std::memory_order_relaxed)) {
            if (g_pose.session != v.session || g_player != v.entity || now_ns >= g_pose.valid_until_ns) {
                g_pending.store(0, std::memory_order_release);
                ++g_stale;
            } else {
                pose = g_pose;
            }
        }
    }
    if (!pose.generation && !g_last.record) return;
    Bytes cur{};
    if (!read(m, v.record, layout, &cur)) {
        ++g_faults;
        if (pose.generation) g_failed = pose.generation;
        return;
    }
    if (!pose.generation || g_failed == pose.generation || g_pending.load(std::memory_order_acquire) != pose.generation) {
        if (g_last.record) restore(v, layout, m, cur);
        return;
    }
    if (!g_last.record || !(cur == g_ours)) g_game = cur;
    g_last = v;
    g_until = pose.valid_until_ns;
    g_generation = pose.generation;
    g_ours = from_pose(pose);
    if (!copy(m, v.record, layout, g_ours, cur)) {
        ++g_faults;
        g_failed = pose.generation;
        g_generation = 0;
        Bytes after{};
        if (read(m, v.record, layout, &after) && prefix_of(after, g_ours, cur)) {
            g_ours = after;
            restore(v, layout, m, after);
        }
        return;
    }
    ++g_written;
    g_last_generation = pose.generation;
}

void message(const building_input::Observation& v, int64_t now_ns, const Layout& layout, const building_input::Memory& m) {
    if (!same_record(v) || static_cast<int32_t>(v.version - g_last.version) < 0) return;  // ignore older steps across wrap
    Bytes cur{};
    if (!read(m, v.record, layout, &cur)) {
        ++g_faults;
        if (g_generation) g_failed = g_generation;
        return;
    }
    if (g_generation && v.version == g_last.version && now_ns < g_until && g_failed != g_generation &&
        g_pending.load(std::memory_order_acquire) == g_generation) {
        if (cur == g_ours) {
            g_confirmed = g_generation;
            return;
        }
        g_failed = g_generation;  // another writer won before the message
    }
    restore(v, layout, m, cur);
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
    s.confirmed_generation = g_confirmed.load();
    s.failed_generation = g_failed.load();
    std::memcpy(out, &s, s.size);
}

void reset_for_tests() {
    std::lock_guard lock(g_mu);
    g_pending = false;
    g_pose = {};
    g_last = {};
    g_confirmed = g_failed = 0;
    g_game = g_ours = {};
    for (auto* c : {&g_visits, &g_written, &g_restored, &g_left, &g_stale, &g_faults, &g_skipped, &g_last_generation})
        c->store(0, std::memory_order_relaxed);
}

}  // namespace kiln::client_aim
