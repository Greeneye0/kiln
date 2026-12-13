// SPDX-License-Identifier: MIT
#pragma once

#include <array>
#include <atomic>
#include "services/kiln_attachments.h"
#include "services/kiln_window_clock.h"

namespace kw::rider_realm {

// Single authoritative tick writer. Engine workers read only value snapshots, never ECS or query memory.
template <size_t MaxPlayer> class Book {
    static_assert(std::atomic<uint64_t>::is_always_lock_free && std::atomic<uint32_t>::is_always_lock_free);

public:
    void begin(uint64_t world, uint64_t step) {
        stop();
        epoch_.fetch_add(1); // the same (world, step) can be reused after STOPPING
        world_.store(world);
        step_.store(step);
    }

    // Opens the current Pre frame on first use so earlier Pre subscribers can resolve realm proofs in the same step,
    // without disturbing proofs already published for that exact (world, step).
    bool ensure(uint64_t world, uint64_t step, uint32_t phase) {
        if (phase != KILN_WINDOW_PRE || !world || !step) return false;
        if (!frame(world, step)) begin(world, step);
        return true;
    }

    void stop() { step_.store(0); }

    bool frame(uint64_t world, uint64_t step) const {
        return world && step && step_.load() == step && world_.load() == world && step_.load() == step;
    }

    bool publish(const KilnAttachmentKey& key, uint32_t realm, uint64_t step, uint32_t phase) {
        if (phase != KILN_WINDOW_PRE || !player(key) || !frame(key.world, step)) return false;
        auto& proof = proofs_[key.entity];
        proof.version.fetch_add(1);
        proof.epoch.store(epoch_.load());
        proof.world.store(key.world);
        proof.step.store(step);
        proof.session.store(key.player_session);
        proof.generation.store(key.generation);
        proof.realm.store(realm);
        proof.version.fetch_add(1);
        return true;
    }

    void invalidate(uint32_t entity) {
        if (!entity || entity > MaxPlayer) return;
        auto& proof = proofs_[entity];
        proof.version.fetch_add(1);
        proof.step.store(0);
        proof.version.fetch_add(1);
    }

    template <class IsLive>
    bool current(const KilnAttachmentKey& key, uint32_t realm, uint64_t step, IsLive is_live) const {
        if (!player(key) || !frame(key.world, step)) return false;
        const auto& proof = proofs_[key.entity];
        const auto epoch = epoch_.load();
        const auto version = proof.version.load();
        if (!version || version % 2) return false;
        return proof.epoch.load() == epoch && proof.world.load() == key.world && proof.step.load() == step &&
            proof.session.load() == key.player_session && proof.generation.load() == key.generation &&
            proof.realm.load() == realm && proof.version.load() == version && frame(key.world, step) &&
            is_live(key.world, step) && epoch_.load() == epoch;
    }

    static bool player(const KilnAttachmentKey& key) {
        return key.entity && key.entity <= MaxPlayer && key.world && key.player_session;
    }

private:
    struct Proof {
        std::atomic<uint64_t> version{}, epoch{}, world{}, step{}, session{};
        std::atomic<uint32_t> generation{}, realm{};
    };

    std::array<Proof, MaxPlayer + 1> proofs_;
    std::atomic<uint64_t> epoch_{}, world_{}, step_{};
};

// The rider's identity for a proof: the exact key kiln.attachments opens. Only while kiln.attachments is held (the
// entity lifetime hold answers KILN_ERR_UNAVAILABLE) may the lab drill's direct player check stand in; any other
// refusal, or a different key, never falls back. `lab_player` runs only in that case.
template <class LabPlayer>
bool identity(KilnResult opened, const KilnAttachmentKey& observed, const KilnAttachmentKey& rider, LabPlayer&& lab_player) {
    if (opened == KILN_OK)
        return observed.entity == rider.entity && observed.generation == rider.generation &&
               observed.world == rider.world && observed.player_session == rider.player_session;
    return opened == KILN_ERR_UNAVAILABLE && lab_player();
}
}
