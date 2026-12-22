// SPDX-License-Identifier: MIT
#pragma once

#include "rider_identity.h"
#include <array>
#include <atomic>
#include <cstdint>

namespace kw::rider_fall {

inline constexpr uint32_t MaxPlayer = 1023;
struct Key {
    uint64_t world;
    uint32_t entity;
    uint32_t generation;
    uint64_t session;
    bool operator==(const Key&) const = default;
};

struct Hold {
    uint64_t handle = 0;
    Key key{};
    const float* fall_record = nullptr;
    uint64_t step = 0;
    rider_identity::AdmittedRider rider{};  // the admitted rider this hold protects (bound exactly once)
    bool falling = false;    // off the mount: the velocity is the game's
    bool zero_once = false;  // the velocity is still to be zeroed once, as the rider got off
};

// The tick thread serializes mutations. Only current() reads the published proof without the book lock.
// The stock fall record address is only a comparison token and never enters that proof.
class Book {
public:
    uint64_t begin(Key key) {
        if (!key.world || !key.entity || key.entity > MaxPlayer || !key.session ||
            holds_[key.entity].handle || serial_ == (UINT64_MAX >> 10)) return 0;
        const uint64_t handle = (++serial_ << 10) | key.entity;
        holds_[key.entity] = {handle, key};
        auto& proof = proofs_[key.entity];
        proof.world.store(key.world);
        proof.generation.store(key.generation);
        proof.session.store(key.session);
        proof.step.store(0);
        proof.handle.store(handle);
        return handle;
    }

    const Hold& at(uint32_t entity) const { return holds_[entity]; }

    const Hold* find(uint64_t handle) const { return lookup(handle); }

    bool valid(uint64_t handle) const { return lookup(handle) != nullptr; }

    bool bind(uint64_t handle, const rider_identity::AdmittedRider& rider) {
        auto* hold = lookup(handle);
        if (!hold || !rider.complete() || hold->rider.bound()) return false;
        hold->rider = rider;
        return true;
    }

    // The hold's mode. zero_once: the velocity could not be zeroed yet; the next reset does it.
    bool set_mode(uint64_t handle, bool falling, bool zero_once) {
        auto* hold = lookup(handle);
        if (!hold) return false;
        hold->falling = falling;
        hold->zero_once = zero_once;
        return true;
    }

    bool arm(uint64_t handle, Key key, const float* record, uint64_t step) {
        auto* hold = lookup(handle);
        if (!hold || hold->key != key) return false;
        hold->fall_record = record;
        hold->step = step;
        proofs_[key.entity].step.store(record ? step : 0);
        return true;
    }

    // Each handle is unique for the lifetime of the book. Its key never changes. Only a successful
    // arm for this step authorizes a move, even if an earlier Pre already validated the destination.
    bool current(uint64_t handle, Key key, uint64_t step) const {
        if (!handle || !step || !key.entity || key.entity > MaxPlayer) return false;
        const auto& proof = proofs_[key.entity];
        return proof.handle.load() == handle && proof.world.load() == key.world &&
               proof.session.load() == key.session && proof.generation.load() == key.generation &&
               proof.step.load() == step && proof.handle.load() == handle;
    }

    bool matches(uint32_t entity, uint64_t world, uint64_t session, const float* record, uint64_t step) const {
        if (!entity || entity > MaxPlayer || !record || !step) return false;
        const auto& hold = holds_[entity];
        return hold.handle && hold.key.world == world && hold.key.session == session &&
               hold.fall_record == record && hold.step == step;
    }

    bool release(uint64_t handle) {
        auto* hold = lookup(handle);
        if (!hold) return false;
        proofs_[hold->key.entity].handle.store(0);
        *hold = {};
        return true;
    }

    void clear() {
        for (const auto& hold : holds_) if (hold.handle) proofs_[hold.key.entity].handle.store(0);
        holds_ = {};
    }

private:
    const Hold* lookup(uint64_t handle) const {
        const auto& hold = holds_[handle & MaxPlayer];
        return handle && hold.handle == handle ? &hold : nullptr;
    }
    Hold* lookup(uint64_t handle) {
        return const_cast<Hold*>(static_cast<const Book&>(*this).lookup(handle));
    }

    static_assert(std::atomic<uint64_t>::is_always_lock_free && std::atomic<uint32_t>::is_always_lock_free);
    struct Proof {
        std::atomic<uint64_t> handle{}, world{}, session{}, step{};
        std::atomic<uint32_t> generation{};
    };
    std::array<Proof, MaxPlayer + 1> proofs_{};
    std::array<Hold, MaxPlayer + 1> holds_{};
    uint64_t serial_ = 0;
};

}  // namespace kw::rider_fall
