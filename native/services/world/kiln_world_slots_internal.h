/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK, NOT the agent API index): 33.x only, never an ABI promise.
 *
 * Programs laid out by each world's own type order on 33.x (port of kiln#376 by Maskinen, 0.2.0-dev.33.24). A
 * KilnProgramDesc with KILN_INTERNAL_PROGRAM_WORLD_SLOTS_33X in its flags is laid out by the type indices of each world
 * that registers it (a server world, a client world, the prediction storage), so the world's type order never refuses
 * it: the game sorts a component's Dynamic... half under the component's own name (DynamicAggro #7, CurrentTransform
 * #129), and a program that lists both was refused at world start. program_slot answers that world's slots from its
 * registration until its KILN_WORLD_STOPPING, -1 before, after and in a world that refused the program. The bit is
 * kiln.world's own: the engine's descriptors never hold it. For a program of one world only.
 * KILN_INTERNAL_WORLD_CAP_WORLD_SLOTS_33X in kiln.world's capabilities() says this kiln.world knows the bit (an older
 * one refuses it as an unsupported flag).
 *
 * Users: kiln.world (programs.cpp, and its tracked writer in writes.cpp), kiln.creatures (hit_shapes.cpp) and kiln-emf (api_events.cpp: its event relays
 * and the EMF mods' own programs, only where the capability is reported). 33.x documents no such flag for other plugins.
 *
 * 1.0 makes both public in native/core/abi/services/kiln_world.h with the SAME values: KILN_PROGRAM_WORLD_SLOTS
 * (0x10000) and KILN_WORLD_CAP_WORLD_SLOTS (1u << 8). Never renumber them here; on 1.0 this header gives way to those
 * names. Host tests pin both values (world/tests/programs_test.cpp).
 */
#pragma once
#include <cstdint>

// Plain uint32_t, not an enum: OR-ed with kiln_world.h's enums (KILN_PROGRAM_*, KILN_WORLD_CAP_*) an enum of its own
// would be a C++20 deprecated enum-enum conversion.
inline constexpr uint32_t KILN_INTERNAL_PROGRAM_WORLD_SLOTS_33X = 0x10000u;   // KilnProgramDesc.flags; 1.0: KILN_PROGRAM_WORLD_SLOTS
inline constexpr uint32_t KILN_INTERNAL_WORLD_CAP_WORLD_SLOTS_33X = 1u << 8;  // capabilities(); 1.0: KILN_WORLD_CAP_WORLD_SLOTS
