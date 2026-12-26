// SPDX-License-Identifier: MIT
// The rider doesn't hold the mount back. Two rules of the game take a seated rider for a stranger.
//
// The push: a seated rider has no ground under them, so they count as a falling player, and the game pushes creatures
// out from under one. The push's look at the rider's own mount answers that the creature is gone.
//
// The collision: a creature's movement step leaves two ids out of its physics queries, its own and the thing it sits on,
// so its own rider is an obstacle: a climb that is blocked, and with a low seat a mount that is
// pushed into the ground. In the step of a ridden creature an empty second id becomes a rider's, and riders' hits are
// dropped from the answer of the sweep's shape search: all of them while it flies (actor state flag 39), on the ground
// and in a jump only those on a low seat, less than 0.1 m above the top of the shape this very step moves. A body whose
// size a mod changed is judged by its changed shape, one in soft ground by its lifted shape.
//
// Host test: tests/rider_mount_contact_test.cpp.
#pragma once

#include <atomic>
#include <cstdint>
#include <span>

#include "kiln_api.h"

namespace kw::mount_contact {

struct Config {
    const std::atomic<uintptr_t>* server_world = nullptr;  // the server world; a client's own world is left alone
    int64_t world_storage = -1, storage_kind = -1;         // from a world to its storage, and the storage's kind byte
    int64_t actor_state = -1;                              // world/actor.state
    int64_t hit_count = -1;   // from the sweep's frame to the count of its hit list; the data pointer is just below
    int64_t hit_entity = -1;  // the entity id in a hit
    int64_t hit_stride = -1;  // bytes per hit
    int64_t push_found = -1;  // from the push rule's frame to the address of the list of creatures it found
    // MovementColliderConfig's height and maxStepHeightVoxels. Without them no seat counts as low: on the ground a mount
    // then collides with its riders as in 33.x.
    int64_t shape_height = -1, shape_step = -1;
    // How deep the mount stands in soft ground (since 0.2.0-dev.33.34): from the step's slots to its ServerSubmerge,
    // and from that to submergeDepth. Without both the ground counts as firm.
    int64_t submerge_slot = -1, submerge_depth = -1;
};

// Server tick thread, before the step's jobs, when somebody sits, or at the server's start when a mod boards riders. The
// first call hooks the places of the push and of the movement step; later ones do nothing. Each place counts for itself:
// one that stays unhooked is told once to `missing`, with the capability rows that don't hold then, whether its signature
// wasn't found or the hook was refused.
using Missing = void (*)(std::span<const char* const> rows, const char* text);
void arm(KilnOwner owner, const Config& config, Missing missing);
// Removes the hooks and forgets that arm ran. Only while no job runs (the host test).
void disarm();

}  // namespace kw::mount_contact
