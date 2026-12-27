// SPDX-License-Identifier: MIT
// kiln.vfx's model particles (api-appearance D): the model each ParticleBlock "model" key names, learned through
// kiln.internal.model_ref while a world runs and carried to the next start (model_particle_core.h says why and how), and
// for a mod's own model read from the mods' files at this start (model_claims.h).
#pragma once
#include <functional>
#include <set>
#include <string>

#include "kiln_api.h"
#include "cook/vfxcook.h"
#include "model_claims.h"

namespace kvx::mp {
// Reads the installed mods' files for the models they name (boot.cpp knows the mod folders).
using Reader = std::function<Installed()>;
// At boot, before the cook: a game client reads <data>/vfx/cache/model-particles.json for this game build (a dedicated server, which
// draws no model, reads nothing). Any problem: an empty table
// (every model is "not known yet"). Safe to call again (a prepare retry): it reads the file again. Reports the rows
// vfx.model_particles and vfx.model_particle_motion (on with a usable kiln_model module). `reader` is called once, when a
// key is first asked.
void load(const KilnApi* api, KilnOwner owner, Reader reader);
// kvb::CookOptions::model_of: this start's answer for a canonical key (model_particle_core.h start_answer). Records the key,
// so this session learns it again.
kvb::CookOptions::ModelAnswer model_of(const std::string& key, kvb::Guid* model, std::string* why);
// After the boot cook: one post-tick subscription that resolves each recorded key through kiln.internal.model_ref (on the tick
// thread, once per resolver generation), and writes the table when an answer changed. Once per process.
void start(const KilnApi* api, KilnOwner owner);
// The models that neither the game nor Kiln had when the game's resources started (model_missing.h): which of them to take out of
// the served effects (model_particle_core.h gone).
std::set<kvb::Guid> gone(const std::set<kvb::Guid>& missing);
// On boot rollback (build_forget): clears keys queued by the discarded cook without dropping the carried table loaded for this build.
void forget();
}  // namespace kvx::mp
