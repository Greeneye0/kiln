// SPDX-License-Identifier: MIT
// A rider whose head is in rock stays on the creature.
//
// The game tests one point 1.5 m above a player who counts as falling, in every step. When it lies in solid ground, its
// emergency teleport takes the player away at once, often to a place far off. A seated rider counts as falling for the
// whole ride, so one step with the head in a cliff or under a low ceiling is enough, in flight and on the ground
// (docs/re/rider-recovery.md, "Stock emergency return").
//
// For a player in Kiln's care that test answers no: on a Kiln seat, and after getting off until Kiln's own rescue is
// over (rider_recovery.h, in_care). Everybody else gets the game's answer. The teleport of a player who left the
// playable area does not ask this test, so it works for riders too.
//
// Host test: tests/rider_rock_check_test.cpp.
#pragma once

#include <atomic>
#include <cstdint>

#include "kiln_api.h"

namespace kw::rock_check {

inline constexpr const char* kRow = "world.rider_rock_check";

struct Config {
    const std::atomic<uintptr_t>* server_world = nullptr;  // the server world; a client's own world is left alone
    int64_t world_storage = -1, storage_kind = -1;         // from a world to its storage, and the storage's kind byte
    bool (*in_care)(KilnEntity rider) = nullptr;           // asked on the game's worker threads
};

// Server tick thread, when somebody boards, or at the server's start when a mod boards riders. The first call hooks the
// test; later ones do nothing. When it stays unhooked (its signature wasn't found, or the hook was refused), `missing` is
// told once and riding goes on without it.
using Missing = void (*)(const char* text);
void arm(KilnOwner owner, const Config& config, Missing missing);
// Whether the game's test is hooked. Tick thread.
bool holds();
// Removes the hook and forgets that arm ran. Only while no job runs (the host test).
void disarm();

}  // namespace kw::rock_check
