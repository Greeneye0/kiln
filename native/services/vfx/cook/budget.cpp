// SPDX-License-Identifier: MIT
// The budget: what the game's VFX system can still take. Fatal pools refuse on overflow (docs/re/vfx.md 4.3);
// materials (4,096 Pbr materials alive at once) is non-fatal (extra models silently don't draw), so overflow warns and proceeds.
#include "vfxcook.h"

namespace kvb {

uint64_t Budget::room_mesh_bytes() const {
    const uint64_t used = game_.mesh_bytes + mesh_bytes_ + cap_.mesh_margin;
    return cap_.mesh_bytes > used ? cap_.mesh_bytes - used : 0;
}

bool Budget::try_add(const BudgetNeed& need, std::string* why, std::string* warn) {
    uint32_t new_meshes = 0, new_sounds = 0, new_curves = 0, new_streamed = 0;
    for (const Guid& g : need.meshes) new_meshes += meshes_.count(g) ? 0 : 1;
    for (const std::string& s : need.sounds) new_sounds += sounds_.count(s) ? 0 : 1;
    for (const Guid& g : need.curves) new_curves += curves_.count(g) ? 0 : 1;
    for (const std::string& t : need.streamed_textures) new_streamed += streamed_.count(t) ? 0 : 1;
    std::string over;
    auto line = [&](const char* what, uint64_t want, uint64_t room) {
        if (want <= room) return;
        over += (over.empty() ? "" : ", ") + std::string(what) + ": needs " + std::to_string(want) + ", " + std::to_string(room) + " left";
    };
    line("VFX", need.vfx, room_vfx());
    line("meshes", new_meshes, room_meshes());
    line("mesh memory (bytes)", need.mesh_bytes, room_mesh_bytes());
    line("sounds in VFX", new_sounds, room_sounds());
    line("curves", new_curves, room_curves());
    line("streamed textures", new_streamed, room_streamed_textures());
    if (!over.empty()) {
        if (why) *why = over;
        return false;
    }
    if (warn && need.materials > room_materials()) {
        *warn = "materials: needs " + std::to_string(need.materials) + ", " + std::to_string(room_materials()) + " left (above " +
                std::to_string(cap_.materials) + " Pbr materials alive at once, extra models may not draw; registering anyway)";
    }
    vfx_ += need.vfx;
    materials_ += need.materials;
    streamed_.insert(need.streamed_textures.begin(), need.streamed_textures.end());
    mesh_bytes_ += need.mesh_bytes;
    meshes_.insert(need.meshes.begin(), need.meshes.end());
    sounds_.insert(need.sounds.begin(), need.sounds.end());
    curves_.insert(need.curves.begin(), need.curves.end());
    return true;
}

}  // namespace kvb
