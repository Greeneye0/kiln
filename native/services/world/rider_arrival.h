// SPDX-License-Identifier: MIT
// A root attachment taking hold. The child comes from the previous picture, the parent from this one.
// Only the resulting offset goes through the existing swap. No game pointers kept between frames.
#pragma once
#include "rider_seat.h"

namespace kw::rider_view {

class Arrivals {
    enum : uint32_t { Waiting = 1, Easing, Seated, TooFar, NotDrawn, Unavailable, Interrupted };
    struct Row {
        uint32_t child, parent;
        uint64_t id;
        float seconds, limit;
        uint32_t curve;
        double told;
        Arrival result{Waiting, 0};
        Transform previous{};
        bool ready = false, seen = false;
        Pose from{};
        double began = 0;
    };
    std::mutex mutex_;
    std::vector<Row> rows_;
    std::atomic<unsigned> active_{0};

    void finish(Row& row, uint32_t state) {
        if (row.result.state <= Easing) --active_;
        row.result = {state, state == Interrupted ? 0.f : 1.f};
    }

    // Work in metres relative to the body before reducing to float. Signed fixed point subtraction could overflow.
    static bool local(const Transform& child, const Transform& parent, Pose* out) {
        Pose origin = kRoot, p = kRoot;
        for (int i = 0; i < 3; ++i)
            p.at[i] = float((double(child.position[i]) - double(parent.position[i])) / 4294967296.0);
        std::memcpy(origin.turn, parent.orientation, sizeof origin.turn);
        std::memcpy(p.turn, child.orientation, sizeof p.turn);
        if (!sound(origin) || !sound(p)) return false;
        unit(origin);
        *out = compose(inverse(origin), p);
        return sound(*out);
    }

public:
    bool active() const { return active_.load(std::memory_order_acquire) != 0; }

    void clear() {
        const std::lock_guard lock(mutex_);
        rows_.clear();
        active_ = 0;
    }

    bool tell(uint32_t child, uint32_t parent, uint64_t id, float seconds, float limit, uint32_t curve, double now, bool (*stands)()) {
        const std::lock_guard lock(mutex_);
        // off() lowers the slot before taking this lock to clear the world.
        if (!stands()) return false;
        for (auto it = rows_.begin(); it != rows_.end(); ++it) {
            if (it->child != child) continue;
            if (seconds ? it->id >= id : it->id != id || it->parent != parent) return true;
            finish(*it, Interrupted);
            rows_.erase(it);
            break;
        }
        if (seconds) {
            rows_.push_back({child, parent, id, seconds, limit, curve, now});
            ++active_;
        }
        return true;
    }

    Arrival read(uint32_t child, uint64_t id) {
        const std::lock_guard lock(mutex_);
        for (const Row& row : rows_)
            if (row.child == child && (!id || row.id == id)) return row.result;
        return {};
    }

    void previous(uintptr_t world, TransformReader read, double now) {
        const std::lock_guard lock(mutex_);
        for (Row& row : rows_) {
            if (row.result.state == Waiting) {
                if (now - row.told > 1) {
                    finish(row, NotDrawn);
                    continue;
                }
                Transform parent{};
                row.ready = read(world, row.child, &row.previous) && read(world, row.parent, &parent);
            } else if (row.result.state == Easing && !std::exchange(row.seen, false)) {
                // No matching #608 last frame. Never carry this offset into another boarding.
                finish(row, Interrupted);
            }
        }
    }

    bool draw(uint32_t child, uint32_t parent, uintptr_t world, TransformReader read, double now, Pose* target) {
        const std::lock_guard lock(mutex_);
        for (Row& row : rows_) {
            if (row.child != child || row.result.state > Easing) continue;
            if (row.parent != parent) {
                if (row.result.state == Easing) finish(row, Interrupted);
                return false;
            }
            Transform body{};
            if (!row.ready || !read(world, parent, &body)) {
                finish(row, NotDrawn);
                return false;
            }
            if (row.result.state == Waiting) {
                if (!local(row.previous, body, &row.from)) {
                    finish(row, NotDrawn);
                    return false;
                }
                if (apart(row.from, *target) > row.limit) {
                    finish(row, TooFar);
                    return false;
                }
                row.began = now;
            }
            const double t = std::clamp((now - row.began) / row.seconds, 0., 1.);
            if (t >= 1) {
                finish(row, Seated);
                return false;
            }
            row.seen = true;
            const double share = row.curve ? t * (2 - t) : t;
            row.result = {Easing, float(share)};
            *target = between(row.from, *target, share);
            return true;
        }
        return false;
    }
};

}  // namespace kw::rider_view
