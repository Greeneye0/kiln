// SPDX-License-Identifier: MIT
// kiln.vfx's surface module for kiln.ui (kiln_vfx_surface_internal.h): this start's transparent materials' hooks, linked at boot, grafted
// into the game's Grid fragment shader when kiln.ui asks, and the row vfx.surface_transparent from what kiln.ui says. See surface.cpp.
#pragma once
#include <cstdint>
#include <string>
#include <vector>

#include "kiln_api.h"
#include "kiln_vfx_surface_internal.h"

namespace kvb {
struct CookOptions;
struct CookResult;
}

namespace kvx::surface {

// With kiln.vfx's table, before the mods load: the row, pending (what it waits for).
void start(const KilnApi* api, KilnOwner self);
// A completed boot build. Keep the reason for a missing module with the row that reports it.
void publish_build(const kvb::CookResult& r, const kvb::CookOptions& opt);
// The boot build served: its surface module (empty: no transparent material has a hook that passed). off_reason other than
// KILN_CAP_REASON_NONE: no hook can run this start (a switch, this game build, a failed build); off_why is the row's text then.
void publish(const std::vector<uint8_t>& module, uint32_t cases, uint32_t hooks, uint32_t off_reason = 0, const std::string& off_why = {});
// The boot generation was taken back: no module.
void forget();
// kiln-core refused the table: kiln.ui can't ask for the graft this start, and the row says so.
void unpublished();
// kiln.internal.vfx.surface v1.
const KilnVfxSurfaceInternalApi* table();

}  // namespace kvx::surface
