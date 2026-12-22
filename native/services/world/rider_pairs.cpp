// SPDX-License-Identifier: MIT
#include "rider_pairs.h"

#include <algorithm>
#include <array>
#include <atomic>

namespace kw::pairs {
namespace {

std::array<Pair, Max> table{};  // the first `seats` entries, ordered by mount and then rider
std::atomic<size_t> seats{0};

}  // namespace

void publish(std::span<const Pair> pairs) {
    const size_t n = std::min(pairs.size(), Max);
    if (!n && !seats.load(std::memory_order_relaxed)) return;  // a tick without riders writes nothing
    seats.store(0, std::memory_order_release);
    std::copy_n(pairs.begin(), n, table.begin());
    std::sort(table.begin(), table.begin() + n, [](const Pair& a, const Pair& b) {
        return a.mount != b.mount ? a.mount < b.mount : a.rider < b.rider;
    });
    seats.store(n, std::memory_order_release);
}

bool any() { return seats.load(std::memory_order_acquire) != 0; }

std::span<const Pair> riders_of(KilnEntity mount) {
    const std::span<const Pair> all(table.data(), seats.load(std::memory_order_acquire));
    const auto range = std::ranges::equal_range(all, mount, {}, &Pair::mount);
    return {range.begin(), range.end()};
}

}  // namespace kw::pairs
