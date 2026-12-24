// SPDX-License-Identifier: MIT
// The budget: what the game's VFX and material tables can still take.
// Fatal pools (VFX, meshes, mesh memory, sounds, curves, decals, streamed textures) abort the game when exceeded (docs/re/vfx.md 4.3, 5.2),
// so a mod that does not fit those is refused. Pbr materials (4,096) and Grid transparent materials (128) come from a free list whose
// exhaustion only puts overflowed materials into state 4 so their models do not draw — nothing aborts (docs/re/vfx.md 5.1, MaterialAcquire
// 0xcf540 / MaterialUpdate 0xd1490) — so those warn and admit the mod.
#include "vfxcook.h"

namespace kvb {

uint64_t Budget::room_mesh_bytes() const {
    const uint64_t used = game_.mesh_bytes + mesh_bytes_ + cap_.mesh_margin;
    return cap_.mesh_bytes > used ? cap_.mesh_bytes - used : 0;
}

bool Budget::try_add(const BudgetNeed& need, std::string* why, std::vector<std::string>* warnings) {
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
    line("decals (the game's decal material table)", need.decals, room_decals());
    line("streamed textures", new_streamed, room_streamed_textures());
    if (!over.empty()) {
        if (why) *why = over;
        return false;
    }
    if (warnings) {
        if (need.materials > room_materials()) {
            const uint32_t total = game_.materials + materials_ + need.materials;
            warnings->push_back("materials: needs " + std::to_string(need.materials) + ", " + std::to_string(room_materials()) +
                                " left of the game's " + std::to_string(cap_.materials) + " Pbr material slots (" + std::to_string(total) +
                                " total); models using materials past " + std::to_string(cap_.materials) + " stay unloaded and do not draw");
        }
        if (need.grid_materials > room_grid_materials()) {
            const uint32_t total = game_.grid_materials + grid_materials_ + need.grid_materials;
            warnings->push_back("transparent materials (the game's Grid pool, which its building grid shares): needs " +
                                std::to_string(need.grid_materials) + ", " + std::to_string(room_grid_materials()) + " left of " +
                                std::to_string(cap_.grid_materials) + " (" + std::to_string(total) +
                                " total); models using transparent materials past " + std::to_string(cap_.grid_materials) + " stay unloaded and do not draw");
        }
    }
    vfx_ += need.vfx;
    materials_ += need.materials;
    grid_materials_ += need.grid_materials;
    decals_ += need.decals;
    streamed_.insert(need.streamed_textures.begin(), need.streamed_textures.end());
    mesh_bytes_ += need.mesh_bytes;
    meshes_.insert(need.meshes.begin(), need.meshes.end());
    sounds_.insert(need.sounds.begin(), need.sounds.end());
    curves_.insert(need.curves.begin(), need.curves.end());
    return true;
}

}  // namespace kvb
