// SPDX-License-Identifier: MIT
// gate: binder raw (kiln.gate.functions in-core host seam)
// In-core C++ helpers for kiln.gate.functions (services/game_functions_service.cpp): used by boot.cpp,
// other in-core services (ui_map.cpp, ui_values_*.cpp, gate_service.cpp), and hooks.json annotation.
#pragma once

#include <cstdint>
#include <string>

#include "services/kiln_gate_functions.h"

namespace kiln::gate::game_functions {

const KilnGateFunctionsApi* table();
const void* observation_table();
const void* dynamic_host_table();
std::string resolve_address_label(uintptr_t addr);
std::string report_json_text();
uint32_t suspend_owner(KilnOwner owner);
uint32_t resume_owner(KilnOwner owner);

// Hook-map target annotation extension (registered before compat::init in boot.cpp so overlaps see "gameFunction").
void annotate_map_targets(void* json, const char* phase);

}  // namespace kiln::gate::game_functions
