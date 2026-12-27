// SPDX-License-Identifier: MIT
// Kiln's starter modules, embedded as committed: native/services/vfx/shaders/build/*.spv. Building Kiln needs no shader compiler.
#include <cstring>

#include "vfxcook.h"
#include "module_check.h"
#include "../shaders/kiln_vfx_params.h"

#if defined(__clang__)
#pragma clang diagnostic ignored "-Wc23-extensions"
#endif

namespace kvb {
namespace {

const uint8_t kEmitter[] = {
#embed "../shaders/build/kiln_emitter.spv"
};
const uint8_t kSprite[] = {
#embed "../shaders/build/kiln_sprite.spv"
};
const uint8_t kLight[] = {
#embed "../shaders/build/kiln_light.spv"
};
const uint8_t kModel[] = {
#embed "../shaders/build/kiln_model.spv"
};
const uint8_t kDecal[] = {
#embed "../shaders/build/kiln_decal.spv"
};
const uint8_t kDecalGrass[] = {
#embed "../shaders/build/kiln_decal_grass.spv"
};
const uint8_t kSpriteLocal[] = {
#embed "../shaders/build/kiln_sprite_local.spv"
};
const uint8_t kModelLocal[] = {
#embed "../shaders/build/kiln_model_local.spv"
};

}  // namespace

const ModuleInfo& starter_module(Module m) {
    static const ModuleInfo infos[kModuleCount] = {
        {"kiln_emitter", kEmitter, sizeof kEmitter, content_hash(kEmitter, sizeof kEmitter)},
        {"kiln_sprite", kSprite, sizeof kSprite, content_hash(kSprite, sizeof kSprite)},
        {"kiln_light", kLight, sizeof kLight, content_hash(kLight, sizeof kLight)},
        {"kiln_model", kModel, sizeof kModel, content_hash(kModel, sizeof kModel)},
        {"kiln_decal", kDecal, sizeof kDecal, content_hash(kDecal, sizeof kDecal)},
        {"kiln_decal_grass", kDecalGrass, sizeof kDecalGrass, content_hash(kDecalGrass, sizeof kDecalGrass)},
        {"kiln_sprite_local", kSpriteLocal, sizeof kSpriteLocal, content_hash(kSpriteLocal, sizeof kSpriteLocal)},
        {"kiln_model_local", kModelLocal, sizeof kModelLocal, content_hash(kModelLocal, sizeof kModelLocal)},
    };
    return infos[static_cast<int>(m)];
}

std::string check_module(const uint8_t* data, size_t size, ModuleTarget target) {
    return module::check(data, size, target == ModuleTarget::GridFragment ? module::Stage::fragment : module::Stage::compute,
                         target == ModuleTarget::SurfaceProbe ? 1 : 32);
}

}  // namespace kvb
