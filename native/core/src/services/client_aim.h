// SPDX-License-Identifier: MIT
// kiln.client's aim mailbox (client_aim_internal.h, kiln.internal.client.aim v1): the pose a publisher (kiln.camera's
// AimToo) gives the local player's input camera, written by kiln.client's one local input observation (client_input.h)
// as its last step, after the game input, skill input and building input consumers, none of which touch the camera.
// Pure: no game, no hooks. The visit takes the game's memory through building_input::Memory (client_input's guarded
// copies in the game, a fake in tests) and the layout and clock from its caller.
//
// What it writes: ClientPlayerInput.data.camera's position (WorldPosition, 3 x int64, 32.32 fixed point) and rotation
// (quaternion x y z w), at the build's offsets (sigdb render.camera). Distance, fovY, aspect, near and far stay the
// game's. The game's local input writer fills the camera block every frame it has a camera object and skips it when it
// has none; the visit runs after that block, before the step's input message copies the record (for the server and,
// on a joined client, the prediction world).
//
// Restore, only if Kiln's: before its first write into a record the visit keeps the record's own bytes (the game's
// camera of that frame). After a clear or a pose that went stale the next visit of the same record writes those bytes
// back only when the record still holds exactly Kiln's last bytes (the writer skipped its stores: no camera object);
// when anything else is there (the writer's own fresh camera, another writer's) it is left as found.
#pragma once
#include <cstdint>

#include "../client_aim_internal.h"
#include "client_building_input.h"

namespace kiln::client_aim {

// Byte offsets in keen::ecs::ClientPlayerInput (render/client.cpi.camera and render/client.cpi.rotation).
struct Layout {
    uint32_t position;  // 24 bytes
    uint32_t rotation;  // 16 bytes
};
constexpr uint32_t kPositionBytes = 24, kRotationBytes = 16;

// The publisher's side (any thread). bound: the observation link is in (publish refuses otherwise).
KilnResult publish(const KilnClientAimPose& pose, bool bound, KilnEntity player);
void clear(uint64_t generation);
// The client world stopped or its replacement reached the writer first (main thread). The pose and every record Kiln
// wrote are forgotten; the records are gone with the world, so nothing is written back.
void session_ended();

// One visit at the observation point (the client's main thread), for the selected local player only: `record` its
// ClientPlayerInput, `session` the client session of the selection, `now_ns` the steady clock.
void visit(const building_input::Observation& input, int64_t now_ns, const Layout& layout, const building_input::Memory& m);
// The same step confirms a write. A skipped writer must not let a later message repeat the previous step's pose.
void message(const building_input::Observation& input, int64_t now_ns, const Layout& layout, const building_input::Memory& m);

void stats(KilnClientAimStats* out);
void reset_for_tests();

}  // namespace kiln::client_aim
