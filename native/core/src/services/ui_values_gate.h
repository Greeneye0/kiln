// SPDX-License-Identifier: MIT
// localUi.provider on the Gate (v1-gate-local): a mod's request removes one of its own live providers through the
// registration's own Dispose in Kiln.Ui, bound through kiln.internal.ui.values.host (../ui_values_host.h). kiln.ui.values
// (ui_values.cpp) checks the handle, that the provider is live and the requester's, calls Kiln.Ui's disposer with none of
// its locks held, and checks the provider is gone; ui_gate_actions.h turns the outcome into the Gate's answer. No new
// registration store: the handle is the one UiValueRegistration.Handle shows (kiln.ui.values never reuses one), and the
// removal is the one Dispose runs.
#pragma once

#include <cstdint>

#include "../ui_values_host.h"

namespace kiln::uivalues {

enum class GateRemove : uint32_t {
    Removed = 0,     // the requester's live provider: Kiln.Ui disposed its registration, and it is gone
    NotFound = 1,    // no live provider has that handle (never one, removed already, or not a kiln.ui.values handle)
    NotOwn = 2,      // a live provider of another owner: nothing done
    NoDisposer = 3,  // Kiln.Ui never bound its disposer here (it registered no provider in this process): nothing done
    Unbridged = 4,   // Kiln.Ui keeps no registration of that handle it can dispose (an observer, a tint, a chest button,
                     // or a native plugin's own registration): nothing done
    Faulted = 5,     // the disposal threw (Kiln.Ui's log has why)
    Kept = 6,        // Kiln.Ui disposed it, but the provider is still live here
    Raced = 7,       // removed meanwhile by its own Dispose, its mod's unload or its faults (the disposer found nothing)
};

// the requester's provider `h` out through Kiln.Ui's Dispose (the Gate's turn; no lock of the caller held)
GateRemove remove_for_gate(KilnOwner requester, KilnHandle h);
// kiln.internal.ui.values.host bind_gate_disposer
KilnResult gate_disposer_bind(KilnUiGateDisposeFn fn, void* user);
void gate_disposer_reset_for_tests();

}  // namespace kiln::uivalues
