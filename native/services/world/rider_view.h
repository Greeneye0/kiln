// SPDX-License-Identifier: MIT
// How a rider's way is drawn on a player's own game (kiln-world, client world only).
//
// The game puts a rider exactly where the newest EntityAttachment from the server says, and the server changes it about 30
// times a second: at 4 m/s the rider goes in jumps of 13 cm. For a move with a duration (RideSeats.Move with `over`) the
// server also tells everybody near where the rider goes and how long that takes. The place of each frame is worked out here
// from those two. Right before client_entity_attachment reads the component its offset is swapped for that place, and right
// after put back. No other program of the client world reads it.
//
// A rider whose seat names a slot of the mount's body goes with that slot in the same way (rider_seat.h).
//
// A rider nobody told anything about is not touched at all.
#pragma once
#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <mutex>
#include <utility>
#include <vector>

#include "kiln_api.h"
#include "services/kiln_world.h"

namespace kw::client_attachment_slots { struct WorldTransformData; }
namespace kw::rider_view {

// A place on the mount: metres and a unit quaternion (x, y, z, w), as in the game's Offset.
struct Pose {
    float at[3];
    float turn[4];
};
static_assert(sizeof(Pose) == 28);  // kiln-game-value: not a game value: seven floats of Kiln's own rider_view v1 table

inline constexpr float kTestedOffsetMetres = 1e6f;
// Game WorldPosition is signed 32.32 fixed-point (±2^31 m).
inline constexpr float kMaxOffsetMetres = 2147483648.0f;

inline bool sound(const Pose& p) {
    double norm = 0;
    for (float v : p.at)
        if (!std::isfinite(v) || std::abs(v) >= kMaxOffsetMetres) return false;
    for (float v : p.turn) {
        if (!std::isfinite(v)) return false;
        norm += static_cast<double>(v) * v;
    }
    return std::abs(norm - 1.0) <= 0.01;
}

inline bool far_pose(const Pose& p) {
    for (float v : p.at)
        if (std::abs(v) > kTestedOffsetMetres) return true;
    return false;
}

inline double apart(const Pose& a, const Pose& b) {
    const double x = double(a.at[0]) - b.at[0], y = double(a.at[1]) - b.at[1], z = double(a.at[2]) - b.at[2];
    return std::sqrt(x * x + y * y + z * z);
}

// Degrees between the two orientations.
inline double turned(const Pose& a, const Pose& b) {
    double dot = 0, aa = 0, bb = 0;
    for (int i = 0; i < 4; ++i) {
        dot += double(a.turn[i]) * b.turn[i];
        aa += double(a.turn[i]) * a.turn[i];
        bb += double(b.turn[i]) * b.turn[i];
    }
    const double c = std::min(1.0, std::abs(dot) / std::sqrt(aa * bb));
    return 2 * std::acos(c) * 180.0 / 3.14159265358979323846;
}

// A millimetre and a fifth of a degree: nobody sees that step.
inline bool same_place(const Pose& a, const Pose& b) { return apart(a, b) <= 0.001 && turned(a, b) <= 0.2; }

// Straight ahead and the shortest turn, both at an even pace. t in 0..1.
inline Pose between(const Pose& a, const Pose& b, double t) {
    Pose out{};
    for (int i = 0; i < 3; ++i) out.at[i] = static_cast<float>(a.at[i] + (double(b.at[i]) - a.at[i]) * t);
    double dot = 0;
    for (int i = 0; i < 4; ++i) dot += double(a.turn[i]) * b.turn[i];
    const double sign = dot < 0 ? -1 : 1;
    dot = std::min(1.0, std::abs(dot));
    double wa = 1 - t, wb = t;
    if (dot < 0.9995) {
        const double angle = std::acos(dot), s = std::sin(angle);
        wa = std::sin((1 - t) * angle) / s;
        wb = std::sin(t * angle) / s;
    }
    double q[4], norm = 0;
    for (int i = 0; i < 4; ++i) {
        q[i] = wa * a.turn[i] + wb * sign * b.turn[i];
        norm += q[i] * q[i];
    }
    norm = std::sqrt(norm);
    for (int i = 0; i < 4; ++i) out.turn[i] = static_cast<float>(q[i] / norm);
    return out;
}

// What one rider's way looked like on this screen, for the log.
struct Drawn {
    uint32_t rider = 0, body = 0, frames = 0;
    double seconds = 0, step = 0, sent_step = 0;  // the longest step between two frames in metres: drawn, and as sent
    bool arrived = false;
};

// The riders on their way. Any thread; the caller gives the time in seconds.
class Book {
public:
    static constexpr size_t kRows = 256;        // the server keeps at most 256 rides
    // Drawn less than this ago, a rider's next way goes on from that place.
    static constexpr double kGoesOnWithin = 0.25;
    // At the end the rider is held there until the server's own offset has come, but no longer than this. Then they are taken
    // to where the server has them: a move the server gave up must not leave anybody drawn beside the saddle.
    static constexpr double kHolds = 0.5, kFade = 0.07;
    // Neither told nor drawn for this long: forgotten, however long the way still was.
    static constexpr double kForgets = 1.0;
    // Client steps without a frame of a rider who was drawn before: they are off that mount. Back on it they start anew.
    static constexpr uint32_t kGoneSteps = 10;

    // How many riders are on their way. 0: nothing to do for this frame.
    uint32_t count() const { return count_.load(std::memory_order_acquire); }

    // `from`: where they begin when they aren't drawn yet. Null: at the offset the server sent.
    bool glide(uint32_t rider, uint32_t body, const Pose& to, double seconds, double now, const Pose* from = nullptr) {
        if (!rider || !body || !sound(to) || !std::isfinite(seconds) || seconds < 0) return false;
        const std::lock_guard lock(mutex_);
        prune_locked(now);  // so a row found here is a live one
        Row* row = find(rider);
        if (row && row->body != body) {
            drop(*row, false);
            row = nullptr;
        }
        if (!row) {
            row = find(0);
            if (!row) return false;
            *row = Row{};
            row->rider = rider;
            row->body = body;
            count_.fetch_add(1, std::memory_order_release);
        } else if (row->begun) {
            // On from where they are drawn. The time runs from that frame, so the pace has no gap either.
            if (now - row->seen < kGoesOnWithin) {
                row->from = row->drawn;
                row->began = row->seen;
            } else {
                row->begun = false;
            }
        }
        if (!row->begun && from) {
            row->begun = true;
            row->from = *from;
            row->began = now;
        }
        row->to = to;
        row->told = now;
        row->ends = now + seconds;
        return true;
    }

    // The place to draw `rider` at in this frame. False: draw the one the server sent.
    bool draw(uint32_t rider, uint32_t parent, const Pose& sent, double now, Pose* out) {
        const std::lock_guard lock(mutex_);
        Row* row = find(rider);
        if (!row || row->body != parent) return false;
        if (stale(*row, now)) {
            drop(*row, false);
            return false;
        }
        if (!row->begun) {
            row->begun = true;
            row->from = sent;
            row->began = now;
        }
        Pose pose = row->to;
        if (now < row->ends) {
            const double all = row->ends - row->began;
            pose = between(row->from, row->to, all > 0 ? std::clamp((now - row->began) / all, 0.0, 1.0) : 1.0);
        } else if (same_place(sent, row->to)) {
            note(*row, sent, sent, now);
            drop(*row, true);
            return false;
        } else if (now - row->ends > kHolds) {
            if (!row->frames) {  // never drawn on the way: nothing to take them back from
                drop(*row, false);
                return false;
            }
            pose = between(row->drawn, sent, 1 - std::exp(-std::max(0.0, now - row->seen) / kFade));
            if (same_place(pose, sent)) {
                note(*row, sent, sent, now);
                drop(*row, false);
                return false;
            }
        }
        note(*row, pose, sent, now);
        *out = pose;
        return true;
    }

    void clear() {
        const std::lock_guard lock(mutex_);
        for (Row& row : rows_) row = Row{};
        done_.clear();
        count_.store(0, std::memory_order_release);
    }

    // Once each client step: forgets who isn't drawn any more. Hands out what was drawn since the last call.
    std::vector<Drawn> take(double now) {
        const std::lock_guard lock(mutex_);
        prune_locked(now);
        for (Row& row : rows_)
            if (row.rider && row.frames && ++row.missed > kGoneSteps) drop(row, false);
        return std::exchange(done_, {});
    }

private:
    struct Row {
        uint32_t rider = 0, body = 0, frames = 0;
        uint32_t missed = 0;              // client steps since the last frame drawn
        bool begun = false;               // `from` and `began` are set: the way has been drawn
        Pose from{}, to{}, drawn{}, sent{};
        double began = 0, ends = 0;       // of the newest way
        double told = 0;                  // when the newest way came
        double first = 0, seen = 0;       // the first and the last frame drawn
        double step = 0, sent_step = 0;
    };

    Row* find(uint32_t rider) {
        for (Row& row : rows_)
            if (row.rider == rider) return &row;
        return nullptr;
    }

    static void note(Row& row, const Pose& drawn, const Pose& sent, double now) {
        if (row.frames++) {
            row.step = std::max(row.step, apart(row.drawn, drawn));
            row.sent_step = std::max(row.sent_step, apart(row.sent, sent));
        } else {
            row.first = now;
        }
        row.drawn = drawn;
        row.sent = sent;
        row.seen = now;
        row.missed = 0;
    }

    static bool stale(const Row& row, double now) { return now - std::max(row.told, row.seen) > kForgets; }

    void drop(Row& row, bool arrived) {
        if (row.frames && done_.size() < 16)
            done_.push_back({row.rider, row.body, row.frames, row.seen - row.first, row.step, row.sent_step, arrived});
        row = Row{};
        count_.fetch_sub(1, std::memory_order_release);
    }

    void prune_locked(double now) {
        for (Row& row : rows_)
            if (row.rider && stale(row, now)) drop(row, false);
    }

    mutable std::mutex mutex_;
    std::array<Row, kRows> rows_{};
    std::vector<Drawn> done_;
    std::atomic<uint32_t> count_{0};
};

// ---- the client world's part, called by client_attachment_slots.cpp around client_entity_attachment ----

struct Arrival {
    uint32_t state;  // AttachmentArrivalState
    float progress;
};

// Private v1 table for Kiln.Gameplay (kiln.internal.rider_view): the server's message handed on. Any thread.
struct Table {
    KilnServiceHeader header;
    // KILN_ERR_UNAVAILABLE: this game draws riders as the server sends them.
    KilnResult (KILN_CALL* glide)(uint32_t rider, uint32_t body, const Pose* to, float seconds);
    // The rider goes with `slot` of the body (Seats::kNone: with its root again, Seats::kOver: the ride is over). `rest` is
    // where that slot is with the mount at rest, `base` where the rider is then.
    KilnResult (KILN_CALL* seat)(uint32_t rider, uint32_t body, uint32_t slot, const Pose* rest, const Pose* base, float over);
    // Since mod API 0.2.80 (0.2.0-dev.33.37). Zero seconds ends just this relation. A zero id reads the current relation for a child.
    KilnResult (KILN_CALL* ease)(uint32_t child, uint32_t parent, uint64_t id, float seconds, float limit, uint32_t curve);
    KilnResult (KILN_CALL* arrival)(uint32_t child, uint64_t id, Arrival* out);
};
static_assert(sizeof(Table) == sizeof(KilnServiceHeader) + 4 * sizeof(void*));

// keen::ecs::EntityAttachment, checked against the game's own types in ready().
struct Attachment {
    uint32_t parent;
    float local[3], world[3], turn[4];
};
static_assert(sizeof(Attachment) == 44);  // kiln-game-value: kiln.types keen::ecs::EntityAttachment (rider_view.cpp layout_fits checks size and offsets by name)

// Where a slot of a body is in this frame, on its root (client_attachment_slots.cpp). False: not to be read now.
using SlotReader = bool (*)(uintptr_t world, KilnEntity body, uint32_t slot, Pose* out);

using Transform = client_attachment_slots::WorldTransformData;
using TransformReader = bool (*)(uintptr_t world, KilnEntity entity, Transform* out);
void previous(uintptr_t world, TransformReader read);

// The offsets swapped in one slice, on the worker that runs it.
class Swaps {
public:
    void before(KilnGameSlice* slice, const uint64_t* iter, KilnEntity rider, uintptr_t world, SlotReader place_of, TransformReader read);
    void put_back();

private:
    struct Swap {
        void* place;
        Attachment sent, drawn;
    };
    std::vector<Swap> swaps_;
};

void ready();                        // on_ready of a client: checks the layout and publishes the table
void session(int32_t program);       // the wrap stands in this client world: finds the component's list slot
void tick();                         // client Pre: a line for what was drawn, and for a fault
bool drawing();                      // somebody is on their way, or goes with a slot
void off();                          // the world stops, or the wrap is gone

extern double (*clock)();            // seconds, steady (tests set their own)

}  // namespace kw::rider_view
