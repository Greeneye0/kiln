// SPDX-License-Identifier: MIT
// Parts in mods' places (KilnVisualsApi.placed_part_defs / placed_parts / placed_part_state): body_places.cpp; the rules
// are in body_places_core.h.
#pragma once
#include <memory>
#include "kiln_api.h"
#include "services/kiln_visuals.h"

namespace kpp {
class Loads;
}
struct KilnCapsApi;
struct KilnWorldApi;

namespace kpl {

void places_init(const KilnApi* api, KilnOwner owner);
// Reports visuals.body_places; on a player's game with everything there, follows the client world.
void places_ready(const KilnCapsApi* caps, const KilnWorldApi* world);
// Whether parts are drawn here (after places_ready): the stage also hides regions (body_regions.cpp).
bool places_drawn();
void places_retire(KilnOwner owner);
void places_unload();
KilnResult KILN_CALL wings(KilnOwner owner, const KilnVisualsWing* rows, uint32_t count);

// For the equipment hook (any thread): whether some character's parts hide body parts or raise fits, and the masks of one.
// places_caller first, with the resolve's return address: only the program Kiln draws the parts after takes their masks.
// The inventory's doll resolves the same character too; its parts are put on by preview_parts.cpp.
bool places_masks_wanted();
void places_caller(uintptr_t return_address);
bool places_masks(uint32_t entity, uint32_t* hides, uint32_t* fits, void* unused);
// The hook's answer: the slots only the character's parts hide in this step. The stage reads the masks without them.
void places_added(uint32_t entity, uint32_t slots, void* unused);

KilnResult KILN_CALL placed_part_defs(KilnOwner owner, const KilnVisualsPlacedPartDef* defs, uint32_t count,
                                      uint32_t row_size);
KilnResult KILN_CALL placed_parts(KilnOwner owner, uint32_t entity, const KilnVisualsPlacedPart* parts, uint32_t count,
                                  uint32_t row_size, const uint8_t* regions, uint32_t region_count);
KilnResult KILN_CALL placed_part_state(uint32_t entity, KilnVisualsPlacedPartState* out, uint32_t capacity, uint32_t* count);

// ---- the figure of the game's own character preview (preview_parts.cpp), on the thread the game updates it on ----
// kiln-game-value: not a game value: the number the figure goes by in its own list
constexpr uint32_t kPreviewCharacter = 1;
struct PreviewItems;
// Only model IDs cross from the prefix to Update. The item registry belongs to the producer.
std::shared_ptr<const PreviewItems> preview_items(const void* registry, uint32_t list, uint32_t blend);
struct PreviewFigure {
    const void* scene = nullptr;      // the preview's own RenderScene
    std::shared_ptr<const PreviewItems> items;
    uint32_t list = 0;                // whose parts it wears (placed_parts' entity); 0: none
    uint64_t sequence = 0;            // an editor list at the time the figure was named; 0 follows the world
    const void* transform = nullptr;  // WorldTransform, 16-byte aligned
    uint32_t pose = 0, hide = 0, worn_hide = 0, blend = 0;
    uint32_t handles[24]{};
    uint8_t models[24][16]{};
    uint32_t colors[3]{}, hair_gradient = 0, beard_gradient = 0;
};
struct PreviewMasks {
    uint32_t hides = 0, fits = 0;  // of the parts that are drawn now, for the next update
};
bool preview_worn(uint32_t list);
uint64_t preview_sequence(uint32_t list);
// The model an item has for these fits.
bool preview_model(const void* items, uint32_t item, uint32_t blend, uint8_t model[16]);
bool preview_step(const PreviewFigure& figure, kpp::Loads& loads, PreviewMasks* out);
// False while the renderer is unavailable. Retry on the next Update with a live scene.
bool preview_drop(const void* scene, kpp::Loads& loads, bool replacing = false);
bool preview_has();
uint32_t preview_gradient(const void* registry, uint32_t color);

}  // namespace kpl
