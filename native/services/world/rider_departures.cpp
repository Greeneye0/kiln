// SPDX-License-Identifier: MIT
#include "rider_departures.h"

#include <algorithm>
#include <atomic>

namespace kw::departures {
namespace {

std::array<Rider, Max> table{};
Find look_up = nullptr;
std::atomic<size_t> listed{0};
std::atomic<uint32_t> off{0};  // one bit for each entry whose seat let go

bool applied(const Seat& seat) { return std::atomic_ref(*seat.applied).load(std::memory_order_acquire) != 0; }

}  // namespace

void publish(std::span<const Rider> riders, Find find) {
    const size_t n = std::min(riders.size(), Max);
    if (!n && !listed.load(std::memory_order_relaxed)) return;  // a tick without one writes nothing
    listed.store(0, std::memory_order_release);
    off.store(0, std::memory_order_relaxed);
    std::copy_n(riders.begin(), n, table.begin());
    look_up = find;
    listed.store(n, std::memory_order_release);
}

void waiting(Waiting& out) {
    out.riders = 0;
    const size_t n = listed.load(std::memory_order_acquire);
    for (size_t i = 0; i < n; ++i) {
        const Seat seat = look_up(table[i]);
        if (!seat.applied || !seat.parent || applied(seat)) continue;
        out.seats[i] = seat;
        out.riders |= uint32_t{1} << i;
    }
}

void let_go(const Waiting& waited, KilnEntity nobody) {
    const size_t n = waited.riders ? listed.load(std::memory_order_acquire) : 0;
    for (size_t i = 0; i < n; ++i) {
        const uint32_t bit = uint32_t{1} << i;
        if (!(waited.riders & bit) || !applied(waited.seats[i])) continue;
        KilnEntity parent = table[i].parent;
        if (std::atomic_ref(*waited.seats[i].parent).compare_exchange_strong(parent, nobody, std::memory_order_acq_rel))
            off.fetch_or(bit, std::memory_order_release);
    }
}

std::vector<KilnEntity> gone() {
    std::vector<KilnEntity> out;
    const uint32_t bits = off.load(std::memory_order_acquire);
    const size_t n = bits ? listed.load(std::memory_order_acquire) : 0;
    for (size_t i = 0; i < n; ++i)
        if (bits & (uint32_t{1} << i)) out.push_back(table[i].rider);
    return out;
}

}  // namespace kw::departures
