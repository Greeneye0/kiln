// SPDX-License-Identifier: MIT
// A profile entry's switch is not overridden by mod.json's "enabled": false (Beastmaster, Nexus 412, 12-06).
#include <cassert>
#include "mod_switch.h"

using kemf::mod_switch::at_scan;
using kemf::mod_switch::disabled_summary;

// emf/mods drop-ins: mod.json's "enabled" is the default (EMF's "off until switched on in its ini")
static_assert(at_scan(-1, true).enabled_default && !at_scan(-1, true).off_in_profile);
static_assert(!at_scan(-1, false).enabled_default && !at_scan(-1, false).off_in_profile);
// a profile entry switched on: on, even when mod.json ships "enabled": false, so the first start seeds enabled=1
static_assert(at_scan(1, true).enabled_default && !at_scan(1, true).off_in_profile);
static_assert(at_scan(1, false).enabled_default && !at_scan(1, false).off_in_profile);
// a profile entry switched off: off by the profile, and the ini is never seeded with enabled=0, so switching it on in
// the launcher later turns it on
static_assert(at_scan(0, true).enabled_default && at_scan(0, true).off_in_profile);
static_assert(at_scan(0, false).enabled_default && at_scan(0, false).off_in_profile);

int main() {
    assert(disabled_summary("switched off (enabled=0)") == "switched off (enabled=0)");
    assert(disabled_summary("switched off in the profile") == "switched off in the profile");
    assert(disabled_summary("separate host active") == "switched off (separate host active)");
    assert(disabled_summary("") == "switched off");
    return 0;
}
