// SPDX-License-Identifier: MIT
// A rider who goes with a slot of the mount's body, on a player's own game (kiln-world, client world only).
//
// A rider hangs on the mount's root: when the body leans, bows or beats its wings, its back goes away from under them.
// The game knows in every frame where the slots of a body are (AnimationGraphSlotComponent, written by
// update_animation_graph_slots_2 before client_entity_attachment runs). So for a rider whose seat names a slot, the offset the
// program reads (rider_view.h) is worked out in every frame:
//
//   drawn = slot now * (slot at rest)^-1 * the rider's place with the mount at rest      (all on the mount's root, in metres)
//
// The server does the same sum in its own steps and sends the result as the ordinary offset. A screen that isn't told, or
// can't read the slot, shows that.
#pragma once
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <utility>
#include <vector>

#include "client_attachment_slots_math.h"
#include "rider_view.h"

namespace kw::rider_view {

constexpr Pose kRoot{{0, 0, 0}, {0, 0, 0, 1}};

inline void rotate(const float q[4], const double v[3], double out[3]) {
    const double x = q[0], y = q[1], z = q[2], w = q[3];
    const double tx = 2 * (y * v[2] - z * v[1]), ty = 2 * (z * v[0] - x * v[2]), tz = 2 * (x * v[1] - y * v[0]);
    out[0] = v[0] + w * tx + (y * tz - z * ty);
    out[1] = v[1] + w * ty + (z * tx - x * tz);
    out[2] = v[2] + w * tz + (x * ty - y * tx);
}

inline void unit(Pose& p) {
    double norm = 0;
    for (float v : p.turn) norm += double(v) * v;
    norm = std::sqrt(norm);
    for (float& v : p.turn) v = static_cast<float>(v / norm);
}

// b in a's frame, seen from outside: first b, then a. The turn is the same product the game makes of a target and its Offset.
inline Pose compose(const Pose& a, const Pose& b) {
    Pose out{};
    const double at[3] = {b.at[0], b.at[1], b.at[2]};
    double moved[3];
    rotate(a.turn, at, moved);
    for (int i = 0; i < 3; ++i) out.at[i] = static_cast<float>(a.at[i] + moved[i]);
    const double ax = a.turn[0], ay = a.turn[1], az = a.turn[2], aw = a.turn[3];
    const double bx = b.turn[0], by = b.turn[1], bz = b.turn[2], bw = b.turn[3];
    out.turn[0] = static_cast<float>(aw * bx + ax * bw + ay * bz - az * by);
    out.turn[1] = static_cast<float>(aw * by - ax * bz + ay * bw + az * bx);
    out.turn[2] = static_cast<float>(aw * bz + ax * by - ay * bx + az * bw);
    out.turn[3] = static_cast<float>(aw * bw - ax * bx - ay * by - az * bz);
    unit(out);
    return out;
}

inline Pose inverse(const Pose& p) {
    Pose out{{0, 0, 0}, {-p.turn[0], -p.turn[1], -p.turn[2], p.turn[3]}};
    const double at[3] = {-double(p.at[0]), -double(p.at[1]), -double(p.at[2])};
    double moved[3];
    rotate(out.turn, at, moved);
    for (int i = 0; i < 3; ++i) out.at[i] = static_cast<float>(moved[i]);
    unit(out);
    return out;
}

// The place of one slot on its body's root: metres (a scaled body's slots are further out) and the joint's turn without any
// scale. `slots` is the body's AnimationGraphSlotComponent, `body` its RenderTransform of the same frame. False: the body has
// no such slot now, or the two don't belong together.
inline bool slot_place(const uint8_t* slots, uint32_t size, const client_attachment_slots::SlotComponentLayout& layout,
                       const client_attachment_slots::WorldTransformData& body, uint32_t slot, Pose* out) {
    using namespace client_attachment_slots;
    uint64_t mask = 0;
    int64_t origin[3]{};
    if (slot >= layout.slot_count || slot >= 64 || !read_slot_header(slots, size, layout, &mask, origin) ||
        !((mask >> slot) & 1) || !origin_matches_position(origin, body.position)) return false;
    constexpr float one[3] = {1, 1, 1};
    Mat3 turn{};
    if (!quat_scale_to_mat3(body.orientation, one, &turn)) return false;
    const uint8_t* at = slots + layout.local_slots_offset + static_cast<size_t>(slot) * layout.slot_stride;
    double c[4][3];
    for (int col = 0; col < 4; ++col) {
        float v[3];
        std::memcpy(v, at + layout.col_offset[col], sizeof v);
        for (int i = 0; i < 3; ++i) {  // back out of the world's axes: the inverse of a turn is its transpose
            c[col][i] = turn.col[i][0] * v[0] + turn.col[i][1] * v[1] + turn.col[i][2] * v[2];
            if (!std::isfinite(c[col][i])) return false;
        }
    }
    // The joint's axes, straightened: its own scale and the body's don't belong in a turn.
    const auto dot = [](const double* a, const double* b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; };
    const auto straight = [&](double* v) {
        const double length = std::sqrt(dot(v, v));
        if (!(length > 1e-6)) return false;
        for (int i = 0; i < 3; ++i) v[i] /= length;
        return true;
    };
    if (!straight(c[0])) return false;
    const double lean = dot(c[0], c[1]);
    for (int i = 0; i < 3; ++i) c[1][i] -= lean * c[0][i];
    if (!straight(c[1])) return false;
    const double z[3] = {c[0][1] * c[1][2] - c[0][2] * c[1][1], c[0][2] * c[1][0] - c[0][0] * c[1][2],
                         c[0][0] * c[1][1] - c[0][1] * c[1][0]};
    if (dot(z, c[2]) <= 0) return false;  // mirrored: no turn
    const double xx = c[0][0], yy = c[1][1], zz = z[2];
    double q[4];
    if (xx + yy + zz > 0) {
        const double s = 2 * std::sqrt(1 + xx + yy + zz);
        q[3] = s / 4, q[0] = (c[1][2] - z[1]) / s, q[1] = (z[0] - c[0][2]) / s, q[2] = (c[0][1] - c[1][0]) / s;
    } else if (xx > yy && xx > zz) {
        const double s = 2 * std::sqrt(1 + xx - yy - zz);
        q[3] = (c[1][2] - z[1]) / s, q[0] = s / 4, q[1] = (c[1][0] + c[0][1]) / s, q[2] = (z[0] + c[0][2]) / s;
    } else if (yy > zz) {
        const double s = 2 * std::sqrt(1 + yy - xx - zz);
        q[3] = (z[0] - c[0][2]) / s, q[0] = (c[1][0] + c[0][1]) / s, q[1] = s / 4, q[2] = (z[1] + c[1][2]) / s;
    } else {
        const double s = 2 * std::sqrt(1 + zz - xx - yy);
        q[3] = (c[0][1] - c[1][0]) / s, q[0] = (z[0] + c[0][2]) / s, q[1] = (z[1] + c[1][2]) / s, q[2] = s / 4;
    }
    for (int i = 0; i < 3; ++i) out->at[i] = static_cast<float>(c[3][i]);
    for (int i = 0; i < 4; ++i) out->turn[i] = static_cast<float>(q[i]);
    unit(*out);
    return sound(*out);
}

// What one seat on a slot looked like on this screen, for the log.
struct Sat {
    uint32_t rider = 0, body = 0, slot = 0, frames = 0, blind = 0;  // blind: frames in which the slot could not be read
    double seconds = 0, beside = 0;                                 // the furthest from the server's place, in metres
};

// The riders who go with a slot. Any thread; the caller gives the time in seconds.
class Seats {
public:
    static constexpr size_t kRows = 256;
    static constexpr uint32_t kNone = 255;   // the seat goes with the root again
    static constexpr uint32_t kOver = 254;   // the ride is over
    static constexpr uint32_t kSlots = 64;   // more than the game has
    // The server says every seat again every two seconds. One that isn't heard of any more, or not drawn, is forgotten.
    static constexpr double kUntold = 5.0, kForgets = 1.0;
    // After its last frame with a slot the rider stays where the server will have them, until its offset has come.
    static constexpr double kHolds = 0.5;
    // A slot that can't be read for a moment: the rider stays on the body as in the last frame it could.
    static constexpr double kBlind = 0.25;

    uint32_t count() const { return count_.load(std::memory_order_acquire); }

    // What the server says of a seat. The same again changes nothing.
    bool set(uint32_t rider, uint32_t body, uint32_t slot, const Pose& rest, const Pose& base, double over, double now) {
        if (!rider || !body || !sound(rest) || !sound(base) || !std::isfinite(over) || over < 0 ||
            (slot >= kSlots && slot != kNone && slot != kOver)) return false;
        const std::lock_guard lock(mutex_);
        for (Row& row : rows_)
            if (row.rider && now - row.told > kUntold) drop(row);
        Row* row = find(rider);
        if (row && row->body != body) {
            drop(*row);
            row = nullptr;
        }
        if (slot == kOver) {  // the game lets go of the rider in the next frames
            if (row && !row->over) row->over = now + kHolds;
            return true;
        }
        if (!row) {
            if (slot == kNone) return true;
            row = find(0);
            if (!row) return false;
            *row = Row{};
            row->rider = rider;
            row->body = body;
            count_.fetch_add(1, std::memory_order_release);
        }
        row->told = now;
        row->over = 0;
        row->base = base;
        if (row->slot == slot && (slot == kNone || same_place(row->rest, rest))) return true;
        row->was = row->is;
        row->slot = slot;
        row->rest = rest;
        row->began = now;
        row->full = now + over;
        if (slot != kNone) row->named = slot;
        return true;
    }

    // The rider's place with the mount at rest, and a new one: a way that begins goes from the first to the second.
    bool base(uint32_t rider, uint32_t body, Pose* out) const {
        const std::lock_guard lock(mutex_);
        for (const Row& row : rows_)
            if (row.rider == rider && row.body == body) {
                *out = row.base;
                return true;
            }
        return false;
    }
    void rebase(uint32_t rider, uint32_t body, const Pose& to) {
        const std::lock_guard lock(mutex_);
        if (Row* row = find(rider); row && row->body == body) row->base = to;
    }

    // Whether `rider` has a seat to work out in this frame, on which slot (or kNone), and where with the mount at rest.
    bool asks(uint32_t rider, uint32_t parent, const Pose& sent, double now, uint32_t* slot, Pose* base) {
        const std::lock_guard lock(mutex_);
        Row* row = find(rider);
        if (!row || row->body != parent) return false;
        if ((row->frames && now - row->seen > kForgets) || now - row->told > kUntold || (row->over && now > row->over) ||
            (row->slot == kNone && now >= row->full && (same_place(sent, row->base) || now - row->full > kHolds))) {
            drop(*row);
            return false;
        }
        *slot = row->slot;
        *base = row->base;
        return true;
    }

    // The place to draw a rider at whose place with the mount at rest is `at` in this frame. `place` is where `slot` is now,
    // or null when it can't be read. False: draw the one the server sent.
    bool draw(uint32_t rider, uint32_t slot, const Pose& at, const Pose& sent, const Pose* place, double now, Pose* out) {
        const std::lock_guard lock(mutex_);
        Row* row = find(rider);
        if (!row) return false;
        Pose moved = kRoot;                   // what the slot did to the rider since the mount was at rest
        if (row->slot != kNone) {
            if (place && row->slot == slot) {
                moved = compose(*place, inverse(row->rest));
                row->read = now;
            } else {
                ++row->blind;
                if (!row->read || now - row->read > kBlind) return false;
                moved = row->is;
            }
        }
        Pose pose = compose(moved, at);
        if (now < row->full) {
            pose = between(compose(row->was, at), pose, std::clamp((now - row->began) / (row->full - row->began), 0.0, 1.0));
            moved = compose(pose, inverse(at));
        }
        if (!sound(pose)) return false;
        row->is = moved;
        if (!row->frames++) row->first = now;
        row->seen = now;
        row->beside = std::max(row->beside, apart(pose, sent));
        *out = pose;
        return true;
    }

    void clear() {
        const std::lock_guard lock(mutex_);
        for (Row& row : rows_) row = Row{};
        done_.clear();
        count_.store(0, std::memory_order_release);
    }

    // Forgets the seats nobody told of any more. Hands out what was drawn since the last call.
    std::vector<Sat> take(double now) {
        const std::lock_guard lock(mutex_);
        for (Row& row : rows_)
            if (row.rider && (now - row.told > kUntold || (row.over && now > row.over))) drop(row);
        return std::exchange(done_, {});
    }

private:
    struct Row {
        uint32_t rider = 0, body = 0, slot = kNone, named = kNone, frames = 0, blind = 0;
        Pose base = kRoot, rest = kRoot;
        Pose was = kRoot, is = kRoot;         // what the seat did to the rider: before the last change, and in the last frame
        double began = 0, full = 0;           // of the change to this slot
        double told = 0, over = 0, first = 0, seen = 0, read = 0, beside = 0;
    };

    Row* find(uint32_t rider) {
        for (Row& row : rows_)
            if (row.rider == rider) return &row;
        return nullptr;
    }

    void drop(Row& row) {
        if ((row.frames || row.blind) && done_.size() < 16)
            done_.push_back({row.rider, row.body, row.named, row.frames, row.blind, row.seen - row.first, row.beside});
        row = Row{};
        count_.fetch_sub(1, std::memory_order_release);
    }

    mutable std::mutex mutex_;
    std::array<Row, kRows> rows_{};
    std::vector<Sat> done_;
    std::atomic<uint32_t> count_{0};
};

}  // namespace kw::rider_view
