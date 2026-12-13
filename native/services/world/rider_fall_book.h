// SPDX-License-Identifier: MIT
#pragma once

#include <array>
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
};

// The production caller serializes mutations and reads. The book only retains an address as a comparison token.
class Book {
public:
    uint64_t begin(Key key) {
        if (!key.world || !key.entity || key.entity > MaxPlayer || !key.session ||
            holds_[key.entity].handle || serial_ == (UINT64_MAX >> 10)) return 0;
        const uint64_t handle = (++serial_ << 10) | key.entity;
        holds_[key.entity] = {handle, key};
        return handle;
    }

    const Hold& at(uint32_t entity) const { return holds_[entity]; }

    const Hold* find(uint64_t handle) const { return lookup(handle); }

    bool valid(uint64_t handle) const { return lookup(handle) != nullptr; }

    bool arm(uint64_t handle, Key key, const float* record, uint64_t step) {
        auto* hold = lookup(handle);
        if (!hold || hold->key != key) return false;
        hold->fall_record = record;
        hold->step = step;
        return true;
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
        *hold = {};
        return true;
    }

    void clear() { holds_ = {}; }

private:
    const Hold* lookup(uint64_t handle) const {
        const auto& hold = holds_[handle & MaxPlayer];
        return handle && hold.handle == handle ? &hold : nullptr;
    }
    Hold* lookup(uint64_t handle) {
        return const_cast<Hold*>(static_cast<const Book&>(*this).lookup(handle));
    }

    std::array<Hold, MaxPlayer + 1> holds_{};
    uint64_t serial_ = 0;
};

}  // namespace kw::rider_fall
