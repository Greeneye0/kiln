// SPDX-License-Identifier: MIT
// Parts in mods' places (KilnVisualsApi.placed_part_defs / placed_parts / placed_part_state): body_places.cpp; the rules
// are in body_places_core.h.
#pragma once
#include "kiln_api.h"
#include "services/kiln_visuals.h"

struct KilnCapsApi;
struct KilnWorldApi;

namespace kpl {

void places_init(const KilnApi* api, KilnOwner owner);
// Reports visuals.body_places; on a player's game with everything there, follows the client world.
void places_ready(const KilnCapsApi* caps, const KilnWorldApi* world);
// Whether parts are drawn here (after places_ready): the stage also hides regions (body_regions.cpp).
bool places_drawn();
void places_retire(KilnOwner owner);
void places_unload();
KilnResult KILN_CALL wings(KilnOwner owner, const KilnVisualsWing* rows, uint32_t count);

// For the equipment hook (any thread): whether some character's parts hide body parts or raise fits, and the masks of one.
// places_caller first, with the resolve's return address: only the program Kiln draws the parts after takes their masks.
// The inventory's doll resolves the same character and shows none of its parts, so it keeps the game's own body.
bool places_masks_wanted();
void places_caller(uintptr_t return_address);
bool places_masks(uint32_t entity, uint32_t* hides, uint32_t* fits, void* unused);
// The hook's answer: the slots only the character's parts hide in this step. The stage reads the masks without them.
void places_added(uint32_t entity, uint32_t slots, void* unused);

KilnResult KILN_CALL placed_part_defs(KilnOwner owner, const KilnVisualsPlacedPartDef* defs, uint32_t count,
                                      uint32_t row_size);
KilnResult KILN_CALL placed_parts(KilnOwner owner, uint32_t entity, const KilnVisualsPlacedPart* parts, uint32_t count,
                                  uint32_t row_size, const uint8_t* regions, uint32_t region_count);
KilnResult KILN_CALL placed_part_state(uint32_t entity, KilnVisualsPlacedPartState* out, uint32_t capacity, uint32_t* count);

}  // namespace kpl
