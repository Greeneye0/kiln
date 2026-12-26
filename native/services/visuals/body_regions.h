// SPDX-License-Identifier: MIT
// Hidden body regions (capability visuals.body_regions): body_regions.cpp joins the region files a player's cook wrote into
// the game's models; body_places.cpp's stage asks it to raise the shapes on a character. The rules are in
// body_regions_core.h.
#pragma once
#include <cstdint>
#include <vector>

#include "body_places_core.h"
#include "kiln_api.h"
#include "seh.h"

struct KilnCapsApi;

namespace kbr {

void regions_init(const KilnApi* api, KilnOwner owner);
// Reports visuals.body_regions; on a player's game joins the mods' region files when the game's resources come up.
// `drawn`: parts in mods' places are drawn here (their stage raises the shapes).
void regions_ready(const KilnCapsApi* caps, bool drawn);
void regions_unload();
// The client world's thread, now and then while the parts' stage is in: a model another mod replaced since the join gets its
// regions again when the new copy still has the same vertices, else the log names both. Costs one read when nothing changed.
void regions_refresh();

// The stage's side. Whether some model has a region of a mod joined into it.
bool regions_active();
// The stage cannot read which model a slot draws: nothing is raised.
void regions_fail(const char* why);
// Sets on a slot's instance the shapes of `wanted` that the model in it has, behind the game's own entries, and takes
// Kiln's others off. True while the instance carries a shape of Kiln's. When a call of the game faults, `faulted` gets its
// name and `fault` what it died of: the stage makes no other call then, and says so for both.
bool regions_apply(void* renderer, uint32_t handle, const uint8_t model[16], const std::vector<kpl::Guid>& wanted,
                   const char** faulted, kvis::seh::Fault* fault);

}  // namespace kbr
