// SPDX-License-Identifier: MIT
// Hosts .NET from a private runtime (<game>/kiln/dotnet) and starts Kiln.Host (<game>/kiln/host/Kiln.Host.dll).
// The host gets the same KilnApi table as native plugins.
#pragma once
#include "common.h"

namespace kiln::clr {

// File-only preflight: before native readers, without starting mods or the managed host.
bool packages_present();
bool prepare_mod_files(const KilnApi* api);
bool server_cook_candidates_present();
bool prepare_server_cook(const KilnApi* api);
bool boot(const KilnApi* api);
bool running();

}  // namespace kiln::clr
