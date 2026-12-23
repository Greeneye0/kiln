// SPDX-License-Identifier: MIT
// A seated player's focus follows their body (rider_focus_core.h has the rule and why).
#pragma once

namespace kw {

// on_ready, after attachments_ready(): the layouts from kiln.types, then a server Pre that hooks world/ObserverList once
// somebody sits (the seats of that step are published by the Pre of kiln.world's attachments, which runs before it).
void rider_focus_ready();

}  // namespace kw
