// SPDX-License-Identifier: MIT
// kiln.skills purchase burst (KR-G3ZC): the SKILLS page's 0.5 s purchase highlight drawn on the node bought, by two
// displacement bytes in skills/TreePageDrawNode (purchase_burst.cpp; the rules: purchase_burst_logic.h; sigdb
// client.d/skills-burst.json).
#pragma once

#include "kiln_api.h"

namespace kiln::skills::purchase_burst {

// kiln_plugin_main: on a client where skills.purchase_burst is on and qualified and kiln/config/skills.json does not
// switch it off, changes the burst's two reads (or finds them changed already) and reports the row when it cannot.
void init(const KilnApi* api, KilnOwner owner);

// on_unload: Kiln's two bytes go back to what it found, each only while it still reads what Kiln wrote.
void shutdown();

}  // namespace kiln::skills::purchase_burst
