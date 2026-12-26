// SPDX-License-Identifier: MIT
// The models of the served effects, looked at once more when the game's resources start (model_missing.cpp). The game starts an
// effect only when every model its VfxResource names is loaded, and it waits without an end for one that is not there: such an
// effect never shows, and the game's loader stays busy with it. The cook names a model by what the mods' files or an earlier
// session said (model_particle.h), before kiln.assets has every resource of this start. So each effect that names a model is
// kept until the resources start, and a model that neither the game nor Kiln has then is taken out of it: only that particle
// draws nothing. Game-free (tests/test_model_missing.cpp).
#pragma once
#include <functional>
#include <set>
#include <string>

#include "kiln_api.h"
#include "cook/vfxcook.h"

namespace kvx::mp {

constexpr uint32_t kTypeModel = 0x177394c7u;  // keen::RenderModel

// The models a VfxResource names (its `models` patch points); none for bytes that don't hold together.
std::set<kvb::Guid> models_in(const kvb::Bytes& vfx);
// Takes the patch points of `models` out: how many. The rest of the effect stays as it is, and so does its size.
size_t take_out(kvb::Bytes* vfx, const std::set<kvb::Guid>& models);

// An effect kiln.assets took (boot.cpp serve): kept when it names a model.
void served(const std::string& mod, const std::string& what, const kvb::Guid& guid, const kvb::Bytes& data);
// The build was taken back: nothing is kept.
void unserved();
// After the boot build: has kiln.assets call when the game's resources start, on the game's thread and before the game makes its
// VFX system. changed(vfx, bytes): kiln.assets serves these bytes for the effect now.
void check_served(const KilnApi* api, KilnOwner owner, std::function<void(const kvb::Guid&, const kvb::Bytes&)> changed);

}  // namespace kvx::mp
