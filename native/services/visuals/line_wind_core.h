// SPDX-License-Identifier: MIT
// gate: binder visuals (the breeze on swinging lines: the game-free core)
// The breeze on swinging lines (chains2 of a model), without the game: tests/line_wind_test.cpp runs it as it is.
//
// The game's chain solver has an air speed per line, and a setter for it that nothing in the game calls; a step mixes
// min(1, inverseMass x dragCoefficient x h) of (air x h - the joint's own motion) into each joint's motion, before the distances, spheres, angle
// and reach limits (docs/re/models.md section 9, "Wind"). The cook writes the coefficient, blow() gives the air its speed, every frame, right after
// the game gave the line its gravity. So the strongest wind is a line that moves with the air, never one that is thrown.
//
// The breeze is the game's cloth's: its direction, and 1.5 to 6.5 m/s by three waves. The game's one speed for everything would swing a head of hair as
// one piece, so a line meets the same waves a little later than its neighbour, and a place further down the wind later than one before it. All of
// it follows from the simulation's clock and the place: no state, nothing per frame, the same at any frame rate and after any pause.
#pragma once
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>

#include "../line_wind_format.h"

namespace klw {

// Offsets of this game build (sigdb/symbols/client.d/line-wind.json).
struct Layout {
    uint32_t model_chain = 0;    // the model's data: its RenderModelChainData, relative
    uint32_t chain_lines = 0;    // RenderModelChainData: its chains2, relative
    uint32_t line_bytes = 0;     // sizeof RenderModelChain2
    uint32_t inst_lines = 0;     // the render instance: its line records
    uint32_t inst_count = 0;     // and how many
    uint32_t record_bytes = 0;   // a record, which begins with the line's id
    uint32_t inst_place = 0;     // where the instance is: 3 x s64, 32.32 metres
    uint32_t ctx_time = 0;       // the render system: the simulation's clock, s64 ns
    uint32_t ctx_queue = 0;      // the queue in front of the lines' pool, or null
    uint32_t ctx_pool = 0;       // the pool
    uint32_t queue_pool = 0;     // the pool the queued setter actually uses
    uint32_t queue_room = 0;     // number of entries in the queue's id-to-slot table
    uint32_t queue_slots = 0;    // the table, u16 slots inline
    uint32_t pool_room = 0;      // number of slots in this scene's pool
    uint32_t pool_blocks = 0;    // where the setter writes
};

// kiln-game-value: not a game value: Kiln's own gusts, in ns and m/s, made after the ones the game gives its cloth on client 27410447
// (RenderSimulation). A game with other ones only has its cloth swing in another time than the lines.
constexpr std::array<int64_t, 3> kWaveNs = {5872140000, 2327110000, 944840000};
constexpr float kSpeed = 4.f, kSwell = 2.5f;
// kiln-game-value: not a game value: how much later the breeze reaches the last of a model's lines, a metre down the wind and a metre across it
constexpr double kLineLateNs = 0.6e9, kDownLateNs = 0.125e9, kAcrossLateNs = 0.1e9;
constexpr double kMetre = 1.0 / 4294967296.0;  // kiln-game-value: not a game value: 32.32 fixed point
constexpr double kTurn = 6.283185307179586;

struct Wave {
    float c = 1.f, s = 0.f;
};
using Waves = std::array<Wave, kWaveNs.size()>;

// Where the waves are at `ns`, `late` ns behind it. Each in its own period first: no clock and no place is too far, and both keep their nanoseconds.
inline Waves waves_at(int64_t ns, double late = 0) {
    Waves w;
    for (size_t i = 0; i < w.size(); ++i) {
        const auto period = static_cast<double>(kWaveNs[i]);
        const double a = kTurn * (static_cast<double>(ns % kWaveNs[i]) - std::fmod(late, period)) / period;
        w[i] = {static_cast<float>(std::cos(a)), static_cast<float>(std::sin(a))};
    }
    return w;
}

struct Air {
    float x = 0, y = 0, z = 0;
};

class Breeze {
public:
    // The lines of one model repeat their shifts after this many; the game's solver knows 512 lines at once.
    static constexpr size_t kLines = 64;  // kiln-game-value: not a game value: a power of two

    // to: where the game's breeze blows, as its own function says it. False (and no wind) when that isn't a direction.
    bool set(float x, float y, float z) {
        const double n = std::sqrt(static_cast<double>(x) * x + static_cast<double>(y) * y + static_cast<double>(z) * z);
        if (!(n > 0.5 && n < 2.0)) return false;
        to_ = {static_cast<float>(x / n), static_cast<float>(y / n), static_cast<float>(z / n)};
        // neighbours far apart, all of them spread evenly: the golden ratio's multiples
        for (size_t i = 0; i < kLines; ++i) {
            const double part = static_cast<double>(i) * 0.6180339887498949;
            late_[i] = waves_at(static_cast<int64_t>((part - std::floor(part)) * kLineLateNs));
        }
        return true;
    }

    // The waves at a place (32.32 metres) at a time of the simulation.
    Waves here(int64_t now_ns, const int64_t place[3]) const {
        const double x = static_cast<double>(place[0]) * kMetre, z = static_cast<double>(place[2]) * kMetre;
        const double late = (x * to_.x + z * to_.z) * kDownLateNs + (x * to_.z - z * to_.x) * kAcrossLateNs;
        return waves_at(now_ns, late);
    }

    // The air at the model's line `i`.
    Air at(const Waves& w, size_t i) const {
        const Waves& late = late_[i % kLines];
        float swell = 0;
        for (size_t k = 0; k < w.size(); ++k) swell += w[k].c * late[k].c + w[k].s * late[k].s;  // cos(now - late)
        const float speed = kSpeed + kSwell * swell / static_cast<float>(w.size());
        return {to_.x * speed, to_.y * speed, to_.z * speed};
    }

private:
    Air to_{};
    std::array<Waves, kLines> late_{};
};

template <class T>
inline T read(const void* at, size_t offset = 0) {
    T v;
    std::memcpy(&v, static_cast<const uint8_t*>(at) + offset, sizeof v);
    return v;
}

// One model's lines, on the thread that has just given them their gravity: the air of each marked line, through queued(queue, id, const float*)
// where the scene has a queue, else direct(pool, index, const float*). How many it set. No lock, no allocation, no state.
template <class Queued, class Direct>
inline uint32_t blow(const Layout& l, const Breeze& breeze, const void* ctx, const void* inst, const void* model, Queued&& queued, Direct&& direct) {
    if (!ctx || !inst || !model) return 0;
    // The game can return before touching the list. A line's place fits in a word on both paths.
    uint64_t n = read<uint64_t>(inst, l.inst_count);
    if (!n || n > UINT16_MAX) return 0;
    const auto* records = read<const uint8_t*>(inst, l.inst_lines);
    if (!records) return 0;
    const auto* chain = static_cast<const uint8_t*>(model) + l.model_chain;
    const auto to_chain = read<int32_t>(chain);
    if (!to_chain || int64_t{l.model_chain} + to_chain < 0) return 0;
    const uint8_t* list = chain + to_chain + l.chain_lines;
    const auto to_lines = read<int32_t>(list);
    if (!to_lines || int64_t{l.model_chain} + to_chain + l.chain_lines + to_lines < 0) return 0;
    // kiln-game-value: kiln.types keen::BlobArray (self-relative i32 at +0, u32 count at +4)
    const auto have = read<uint32_t>(list, 4);
    if (!have || have > UINT16_MAX) return 0;
    if (have < n) n = have;
    const uint8_t* line = list + to_lines;
    void* const queue = read<void*>(ctx, l.ctx_queue);
    void* pool = nullptr;
    uint64_t room = 0;
    Waves waves;
    uint32_t set = 0;
    for (uint64_t i = 0; i < n; ++i, line += l.line_bytes) {
        if (!kiln::line_wind::marked(line)) continue;
        // The direct setter trusts its index. The queued one trusts both the id's low half and the slot there.
        const auto id = read<uint32_t>(records, i * l.record_bytes);
        const uint32_t low = id & 0xffffu;
        if (queue ? (!id || low >= l.queue_room) : !low) continue;
        const uint32_t slot = queue ? read<uint16_t>(queue, l.queue_slots + low * sizeof(uint16_t)) : low - 1;
        if (slot == UINT16_MAX) continue;
        if (!pool) {
            pool = queue ? read<void*>(queue, l.queue_pool) : read<void*>(ctx, l.ctx_pool);
            if (!pool || !read<void*>(pool, l.pool_blocks)) return 0;
            room = read<uint64_t>(pool, l.pool_room);
            if (!room || room > UINT16_MAX) return 0;
        }
        if (slot >= room) continue;
        if (!set) {
            const std::array<int64_t, 3> place = read<std::array<int64_t, 3>>(inst, l.inst_place);
            waves = breeze.here(read<int64_t>(ctx, l.ctx_time), place.data());
        }
        const Air air = breeze.at(waves, i);
        const float v[3] = {air.x, air.y, air.z};
        if (queue) queued(queue, id, v);
        else direct(pool, slot, v);
        ++set;
    }
    return set;
}

}  // namespace klw
