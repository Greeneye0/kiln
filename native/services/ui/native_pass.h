// SPDX-License-Identifier: MIT
// kiln.ui.native v1 (native/services/ui/native_pass.{h,cpp}): drawing inside the game's own immediate-mode UI.
// Idle until a mod registers a pass or recorded list: no hooks, no game-memory reads, no per-frame work.
#pragma once

#include "services/kiln_ui_native.h"

namespace kui {

// Service table published in kiln_plugin_main as "kiln.ui.native". Calling this does no hooks or lookups.
const KilnUiNativeApi* native_pass_table();

// Called by owner_retire.cpp when an owner is revoked (any thread, including from inside its own callback).
void native_pass_owner_retired(KilnOwner owner);

// Called on clean process exit (on_unload): releases any held text-input state and tears down hooks.
void native_pass_unload();

}  // namespace kui
