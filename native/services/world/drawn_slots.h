// SPDX-License-Identifier: MIT
// Where the slots of a body are drawn on a player's own game, for a mod's own code (kiln-world, client world only).
//
// The game writes the place of every slot in each frame (AnimationGraphSlotComponent; the rider on a slot reads it too,
// rider_seat.h). A mod may ask from any thread, so nothing of the game is read for it there: the first ask puts the body on a list,
// the client world copies the listed bodies' slots at the start of each of its steps, and an ask is answered from the copies. A
// point's speed is what it moved between two of them.
#pragma once
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <utility>
#include <vector>

#include "client_attachment_slots_math.h"
#include "kiln_api.h"
#include "rider_seat.h"

namespace kw::drawn_slots {

enum State : int32_t { kDrawn = 0, kWaiting = 1, kNotHere = 2, kNoSlot = 3 };

// What an ask gets (kiln.internal.drawn_slots v1; Kiln.Vfx reads it).
struct Answer {
    uint32_t size;
    int32_t state;
    double at[3];       // world metres
    float turn[4];      // x, y, z, w: the joint's right, up and forward, without any scale
    float velocity[3];  // metres a second, the body's own way included
    float age;          // seconds since the copy this comes from was made
};
static_assert(sizeof(Answer) == 64);  // kiln-game-value: not a game value: Kiln's own drawn_slots v1 table

struct Table {
    KilnServiceHeader header;
    // Any thread. KILN_ERR_UNAVAILABLE: this game's slots can't be read.
    KilnResult (KILN_CALL* read)(uint32_t body, uint32_t slot, const float* offset, Answer* out);
};
static_assert(sizeof(Table) == sizeof(KilnServiceHeader) + sizeof(void*));

// The bodies asked about. Any thread; the caller gives the time in seconds.
class Book {
public:
    static constexpr size_t kBodies = 64;
    static constexpr double kForgets = 2.0;  // nobody asked for this long: no longer copied
    static constexpr double kWindow = 0.05;  // a speed is taken over this long at least, and under twice it
    static constexpr double kGap = 0.25;     // copies further apart have no speed between them
    // A body that moved further than max(kJump, kFastest * seconds) between two copies was put there: no speed.
    static constexpr double kJump = 1.0, kFastest = 100.0;

    // How many bodies are on the list. 0: nothing to copy.
    uint32_t count() const { return count_.load(std::memory_order_acquire); }

    // The point `offset` along the joint's own axes (unscaled body metres) from the joint in `slot` (the game's number) of `body`.
    Answer read(uint32_t body, uint32_t slot, const float offset[3], double now) {
        Answer out{};
        out.size = sizeof out;
        out.state = kWaiting;
        const std::lock_guard lock(mutex_);
        Row* row = find(body);
        if (!row) {
            add(body, now);
            return out;
        }
        row->asked = now;
        if (!row->looked) return out;
        if (!row->here) {
            out.state = kNotHere;
            return out;
        }
        if (!point(row->now, slot, offset, out.at, out.turn)) {
            out.state = kNoSlot;
            return out;
        }
        out.state = kDrawn;
        out.age = static_cast<float>(std::max(0.0, now - row->now.time));
        const double dt = row->now.time - row->older.time;
        double was[3];
        float unused[4];
        if (dt > 0.001 && point(row->older, slot, offset, was, unused))
            for (int i = 0; i < 3; ++i) out.velocity[i] = static_cast<float>((out.at[i] - was[i]) / dt);
        return out;
    }

    // The client world, at the start of a step: the bodies to copy.
    void wanted(double now, std::vector<uint32_t>* bodies) {
        const std::lock_guard lock(mutex_);
        std::erase_if(rows_, [now](const Row& row) { return now - row.asked > kForgets; });
        count_.store(static_cast<uint32_t>(rows_.size()), std::memory_order_release);
        bodies->clear();
        for (const Row& row : rows_) bodies->push_back(row.body);
    }

    // What was found of one of them: its AnimationGraphSlotComponent, or null when this screen has no such body.
    void copied(uint32_t body, const uint8_t* bytes, const client_attachment_slots::SlotComponentLayout& layout, double now) {
        const std::lock_guard lock(mutex_);
        Row* row = find(body);
        if (!row) return;
        layout_ = layout;
        row->looked = true;
        Copy copy;
        uint64_t mask = 0;
        if (!bytes || !client_attachment_slots::read_slot_header(bytes, layout.anim_slot_size, layout, &mask, copy.root)) {
            row->here = false;
            row->now = row->older = row->newer = Copy{};
            return;
        }
        copy.time = now;
        copy.bytes.assign(bytes, bytes + layout.anim_slot_size);
        if (!row->here || now - row->now.time > kGap || jumped(row->now, copy)) {
            row->older = row->newer = copy;
        } else if (now - row->newer.time >= kWindow) {
            row->older = std::move(row->newer);
            row->newer = copy;
        }
        row->now = std::move(copy);
        row->here = true;
    }

    void clear() {
        const std::lock_guard lock(mutex_);
        rows_.clear();
        count_.store(0, std::memory_order_release);
    }

private:
    struct Copy {
        double time = 0;
        int64_t root[3]{};  // the component's origin: the body's place, 32.32 metres
        std::vector<uint8_t> bytes;
    };
    struct Row {
        uint32_t body = 0;
        double asked = 0;
        bool looked = false, here = false;
        Copy now, older, newer;  // `older` is what a speed is taken from
    };

    static double metres(int64_t fixed) { return static_cast<double>(fixed) / 4294967296.0; }

    static bool jumped(const Copy& a, const Copy& b) {
        double sum = 0;
        for (int i = 0; i < 3; ++i) {
            const double d = metres(b.root[i] - a.root[i]);
            sum += d * d;
        }
        return std::sqrt(sum) > std::max(kJump, kFastest * (b.time - a.time));
    }

    // False: the body had no such slot in this copy.
    bool point(const Copy& copy, uint32_t slot, const float offset[3], double at[3], float turn[4]) const {
        if (copy.bytes.empty()) return false;
        client_attachment_slots::WorldTransformData world;  // no turn: the slot comes out in the world's axes
        std::memcpy(world.position, copy.root, sizeof world.position);
        rider_view::Pose pose{};
        const auto size = static_cast<uint32_t>(copy.bytes.size());
        if (!rider_view::slot_place(copy.bytes.data(), size, layout_, world, slot, &pose)) return false;
        // The offset goes along the joint's axes as the game wrote them, so a scaled body's point is scaled with it.
        const uint8_t* joint = copy.bytes.data() + layout_.local_slots_offset + static_cast<size_t>(slot) * layout_.slot_stride;
        float axis[3][3];
        for (int i = 0; i < 3; ++i) std::memcpy(axis[i], joint + layout_.col_offset[i], sizeof axis[i]);
        for (int i = 0; i < 3; ++i) {
            at[i] = metres(copy.root[i]) + pose.at[i] + double(axis[0][i]) * offset[0] + double(axis[1][i]) * offset[1] +
                    double(axis[2][i]) * offset[2];
            if (!std::isfinite(at[i])) return false;
        }
        std::memcpy(turn, pose.turn, sizeof pose.turn);
        return true;
    }

    Row* find(uint32_t body) {
        for (Row& row : rows_)
            if (row.body == body) return &row;
        return nullptr;
    }

    // A full list gives up the body asked about longest ago.
    void add(uint32_t body, double now) {
        if (rows_.size() >= kBodies)
            rows_.erase(std::min_element(rows_.begin(), rows_.end(), [](const Row& a, const Row& b) { return a.asked < b.asked; }));
        rows_.push_back({});
        rows_.back().body = body;
        rows_.back().asked = now;
        count_.store(static_cast<uint32_t>(rows_.size()), std::memory_order_release);
    }

    std::mutex mutex_;
    std::vector<Row> rows_;
    client_attachment_slots::SlotComponentLayout layout_{};
    std::atomic<uint32_t> count_{0};
};

}  // namespace kw::drawn_slots
