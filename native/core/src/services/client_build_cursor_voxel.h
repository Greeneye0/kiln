// SPDX-License-Identifier: MIT
// Client-world level-6 voxel grid reader for kiln.client.build_cursor (reads ecs::VoxelGrid's build.read interface on
// the live client world so BuildCursor.SetTarget reports real terrain material). Windows-only (compiled into kiln-core).
#pragma once
#include <cstdint>

#include "client_build_cursor.h"

namespace kiln::build_cursor_voxel {

// Resolves sigdb build.read once at service init (game client only). Safe when build.read is absent: sampling simply
// stays unavailable and SetTarget falls back to 0 for moved targets.
void init();

// Ensures the client world's ecs::VoxelGrid binding is resolved for (session, client_world). Call on the client world
// thread (client Pre, or begin() on the client world thread) while no client jobs run. Also drains any deferred fault
// log from apply().
void refresh(uint32_t session, uintptr_t client_world);

// Clears any cached binding at or below `session` (client world STOPPING, or session 0).
void clear(uint32_t session);

// Lock-free Voxels source passed into build_cursor::apply(). Never null; returns false from callbacks when unavailable.
const build_cursor::Voxels* source();

}  // namespace kiln::build_cursor_voxel
