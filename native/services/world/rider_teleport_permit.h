// SPDX-License-Identifier: MIT
// gate: binder frame (the stock teleport frame matches a sealed Kiln packet against its live ECS slot)
#pragma once

#include <array>
#include <atomic>
#include <cstdint>
#include <cstring>

namespace kw::rider_teleport {

using Packet = std::array<uint8_t, 80>;

// The exact stock profile takes the remove-only branch for a nonzero applied byte. The two
// four-byte nonce fields are padding in its Teleport layout. A new packet is always sealed.
inline void seal(Packet& packet, uint64_t serial, size_t applied, size_t target, size_t find_ground) {
    packet[applied] = 1;
    std::memcpy(packet.data() + target + sizeof(uint32_t), &serial, sizeof(uint32_t));
    const auto high = static_cast<uint32_t>(serial >> 32);
    std::memcpy(packet.data() + find_ground + sizeof(uint8_t), &high, sizeof high);
}

// Published from server Pre; the next Pre and STOPPING run after this world's jobs drain.
// Workers never wait. The release publication makes the same-frame facts immutable to them.
class Permit {
public:
    void publish(uint64_t world, uint64_t step, uint32_t rider, const uint8_t* address, const Packet& packet) {
        world_ = world;
        rider_ = rider;
        address_ = address;
        packet_ = packet;
        step_.store(step, std::memory_order_release);
    }
    bool active(uint64_t step) const {
        return step && step_.load(std::memory_order_acquire) == step;
    }
    bool matches(uint64_t world, uint64_t step, uint32_t rider, const uint8_t* address) const {
        return active(step) && world == world_ && rider == rider_ && address == address_ &&
               std::memcmp(address, packet_.data(), packet_.size()) == 0;
    }
    bool claim(uint64_t world, uint64_t step, uint32_t rider, const uint8_t* address) {
        return matches(world, step, rider, address) && step_.compare_exchange_strong(step, 0, std::memory_order_acq_rel);
    }
    void revoke() { step_.store(0, std::memory_order_release); }

private:
    static_assert(std::atomic<uint64_t>::is_always_lock_free);
    std::atomic<uint64_t> step_{0};
    uint64_t world_ = 0;
    uint32_t rider_ = 0;
    const uint8_t* address_ = nullptr;
    Packet packet_{};
};
}  // namespace kw::rider_teleport
