// SPDX-License-Identifier: MIT
// kiln.visuals: whose figure the game's own character preview shows (docs/re/bone-layer.md, "The character preview"). Two
// characters can look alike in the same preview, so the records of the figure that is meant carry a mark. Shared by its
// shape (preview_shape.cpp) and its parts (preview_parts.cpp).
#pragma once

#include <cstdint>

#include "kiln_api.h"
#include "services/kiln_character_editor.h"

namespace kpw {

enum User : uint32_t { kShape, kParts, kUsers };
using Lost = void (*)();  // the mark can't be made any more; on a thread of the game's

// False: a place in the game is missing on this build. Each user asks once, before it links anything.
bool ready(const KilnApi* api, KilnOwner owner);
// The link that marks is in while one of them uses it. What was marked before it went out counts for nobody. KILN_OK, or why
// it could not be made.
KilnResult use(User user, bool on, Lost lost);

// Whether the call that returns to `caller` fills the records of the figure that is meant now: the one in the open creator's
// slot, at the barber, or on the player's own pages with neither open. `state`: which of them.
bool produced(uintptr_t caller, const void* records, KilnCharEditorState* state);
// Whether these records (the start of the preview's options) are that figure's. Reads them guarded; `faulted`: it could not.
bool shows(const void* records, KilnCharEditorState* state, bool* faulted);

}  // namespace kpw
