// SPDX-License-Identifier: MIT
#pragma once
#include "services/kiln_build.h"
namespace kb {
void block_ready();
void block_caps();
bool block_caps_settled();
bool block_consume_caps_dirty();
void block_tick(const KilnTickInfo*);
void block_mark_tick_dirty();
void block_world_closed();
bool block_damage_read(uintptr_t store, const int32_t cell[3], uint8_t* out, KilnOwner owner = 0);
bool block_damage_apply(uintptr_t store, int64_t now, uint32_t tick, const int32_t cell[3], uint8_t amount,
                        uint8_t* out, KilnOwner owner = 0);
KilnResult KILN_CALL block_at(KilnVec3, KilnBuildBlockInfo*);
KilnResult KILN_CALL find_wall(KilnVec3, KilnVec3, uint32_t, KilnBuildBlockInfo*);
KilnResult KILN_CALL break_box(const KilnBuildBreak*, KilnBuildBreakResult*);
KilnResult break_box_owned(KilnOwner, const KilnBuildBreak*, KilnBuildBreakResult*);
struct DropFields;
bool block_drop_read(bool is_building, uintptr_t registry, uint8_t id, const DropFields&, uint8_t guid[16],
                     int32_t* rate, KilnOwner owner = 0);
// Returns 1=known copied brick, 0=unknown/not loaded, -1=fault (restart required; stop further writes).
int block_base_brick(uintptr_t editor, const int32_t brick[3], KilnVoxel out[512], KilnOwner owner = 0);
bool block_base_available();
void block_base_fault();
// SEH-guarded engine config read; no object with a destructor in __try frames.
bool block_config_read(bool is_building, uintptr_t registry, uint8_t id, int64_t hardness_offset,
                       int64_t health_offset, int32_t* hardness, int32_t* health, KilnOwner owner = 0);
}
