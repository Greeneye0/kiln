// SPDX-License-Identifier: MIT
// kiln.rules.base_count (native/core/abi/services/kiln_base_count.h), published by kiln-rules.dll: rules.cpp calls these.
#pragma once
#include "kiln_api.h"

namespace kiln_rules_base_count {
// From kiln_plugin_main: reads the build's names and publishes the table.
KilnResult publish(const KilnApi* api, KilnOwner owner);
// From on_ready (after kiln.world has loaded): looks up kiln.world's wraps and subscribes to the world and ticks.
void ready();
}  // namespace kiln_rules_base_count
