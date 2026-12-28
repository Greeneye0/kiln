// SPDX-License-Identifier: MIT
// kiln.visuals: a mod's body parts on the figure in the game's own character preview (KilnVisualsFigureApi.figure):
// capability row visuals.preview_parts.
#pragma once

#include <cstdint>

#include "kiln_api.h"
#include "preview_parts_core.h"
#include "services/kiln_caps.h"
#include "services/kiln_visuals.h"

namespace kpp {

// What visuals.cpp knows: the engine's body slot of a KILN_VISUAL_* slot (false: it is none), what a character's overrides
// put in its body slots (false: nothing), and what an item hides (0: nothing, or no such item).
struct Knows {
    bool (*slot)(uint32_t visual_slot, uint32_t* engine_slot);
    bool (*worn)(uint32_t entity, Outfit& out);
    uint32_t (*hides)(uint32_t item, const void* items);
    bool (*there)(uint32_t item, const void* items);
};

// `places`: parts in mods' places and the models' calls work here (body_places.cpp). `why`: why the slots don't, or null.
void parts_ready(const KilnApi* api, KilnOwner owner, const KilnCapsApi* caps, const Knows& knows, const char* why);
KilnResult KILN_CALL figure(KilnOwner owner, const KilnVisualsFigure* figure, uint32_t* left);
// The overrides or the placed parts changed: whether the figure's links are needed. No lock of the caller's held.
void parts_sync();
// A renderer call on the preview scene failed. Leave the world stage alone.
void parts_fault(const char* why);
// Whether a mod's items are among the rows it wears (nobody in the world need have them).
bool parts_items();
void parts_retire(KilnOwner owner);
void parts_unload();

}  // namespace kpp
