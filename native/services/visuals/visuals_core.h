// SPDX-License-Identifier: MIT
#ifndef KILN_VISUALS_CORE_H
#define KILN_VISUALS_CORE_H

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <mutex>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "services/kiln_visuals.h"

namespace kvis {

constexpr uint32_t kAllVisualFlags =
    KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY | KILN_VISUAL_FLAG_OVERRIDE_DYE |
    KILN_VISUAL_FLAG_CLEAR_DYE | KILN_VISUAL_FLAG_PRESERVE_ANIM_SETS |
    KILN_VISUAL_FLAG_LOCAL_PREVIEW | KILN_VISUAL_FLAG_COLORS | KILN_VISUAL_FLAG_BASE_LAYER;

// Colour copies: a copy no resolve used for this long is freed (a resolved slot's dye pointer is read in the same frame,
// docs/re/building.md 3.2.1). At most this many live at once (memory bound only: one per colour set and item registry
// drawn in the last few seconds); past it a slot keeps its dye's colours.
constexpr uint64_t kColorCopyGraceMs = 5000;
constexpr uint64_t kColorCopyReclaimEveryMs = 1000;
constexpr size_t   kMaxColorCopies = 4096;
// A colour set refused at that limit shows its dye (or item colours); the refusals are reported, at most this often.
constexpr uint64_t kColorCopyCapLogEveryMs = 60000;
constexpr uint32_t kMaxItemInfoBytes = 64u * 1024u;               // defensive cap on the reflected keen::ItemInfo size
constexpr uint32_t kMaxPreviewRecordBytes = 256;                  // defensive cap on the preview's appearance record size

constexpr uint32_t kVisualEqSlotCount = KILN_VISUAL_MAIN_HAND + 1; // 0..6 (Head..MainHand)
// Body slots (since 0.2.0-dev.33.17): skin, eyebrow and eye colours (KEEP + COLORS only) and hair and beard (ITEM, HIDE, KEEP;
// colours pick a gradient); since 0.2.0-dev.33.18 the remaining 13 humanoid body parts (ITEM or HIDE; colours come from the
// character's set).
constexpr uint32_t kBodyPartSlotCount = KILN_VISUAL_BODY_FEET - KILN_VISUAL_BODY_HEAD + 1; // 13
constexpr bool is_body_color_slot(uint32_t s) { return s >= KILN_VISUAL_SKIN && s <= KILN_VISUAL_EYES; }
constexpr bool is_body_style_slot(uint32_t s) { return s == KILN_VISUAL_HAIR || s == KILN_VISUAL_BEARD; }
constexpr bool is_body_part_slot(uint32_t s) { return s >= KILN_VISUAL_BODY_HEAD && s <= KILN_VISUAL_BODY_FEET; }
constexpr uint32_t kMaxEngineVisualSlots = 32;                    // defensive cap over engine Count (24)

// Dynamic engine offsets and enum indices resolved from sigdb + kiln.types at on_ready.
struct VisualLayout {
    bool     equipment_valid = false;
    bool     glider_valid = false;
    bool     entity_visuals_valid = false;
    uint32_t item_registry_param_off = 0;                   // ResolveParams.itemRegistry
    uint32_t spawn_item_registry_off = 0;                   // ResolveSpawnEntity Iter -> ItemRegistry*
    uint32_t slot_count = 0;                                // keen::VisualEquippedItems::Count (24)
    uint32_t visual_slot_indices[kVisualEqSlotCount]{};     // [0..6] -> engine VisualEquippedItems index
    uint32_t item_equip_slot_off = 0;                       // keen::ItemInfo.equipment.slot
    uint32_t item_hide_mask_off = 0;                        // keen::ItemInfo.equipment.hideMask
    uint32_t item_blend_shape_mask_off = 0;                 // keen::ItemInfo.equipment.blendShapeMask
    uint32_t item_placed_entity_off = 0;                    // keen::ItemInfo.equipment.placedEntity
    uint32_t item_visual_entity_off = 0;                    // keen::ItemInfo.equipment.visualEntity
    uint8_t  glider_equip_slot = 0;                         // keen::EquipmentSlotType::Glider
    uint8_t  invalid_equip_slot = 0;                        // keen::EquipmentSlotType::Invalid

    // Reflected component layout for server-side non-player visual entity management (villagers / NPCs).
    uint32_t despawn_link_hash = 0;                         // keen::ecs::DespawnLink
    uint32_t despawn_link_size = 0;                         // sizeof(DespawnLink) (8)
    uint32_t despawn_link_parent_off = 0;                   // DespawnLink.parentEntityId (0)
    uint32_t despawn_link_on_death_off = 0;                 // DespawnLink.despawnOnDeath (4)
    uint32_t player_in_range_hash = 0;                      // keen::ecs::PlayerInRange
    uint32_t player_in_range_size = 0;                      // sizeof(PlayerInRange) (1)

    bool     hide_valid = false;
    uint32_t hide_size = 0;                                 // sizeof(Hide) (2)
    uint32_t hide_is_hidden_off = 0;                        // Hide.isHidden (0)

    bool     slot_selection_valid = false;
    uint32_t slot_sel_size = 0;                             // sizeof(SlotSelection)
    uint32_t slot_sel_action_item_id_off = 0;               // SlotSelection.actionItem.itemId
    uint32_t slot_sel_vanity_off[KILN_VISUAL_FEET + 1]{};   // SlotSelection.equipment.vanity{Head..Feet}
    uint32_t slot_sel_armour_off[KILN_VISUAL_FEET + 1]{};   // SlotSelection.equipment.armour{Head..Feet}
    uint32_t slot_sel_shield_off = 0;                       // SlotSelection.equipment.shield
    uint32_t slot_id_entity_off = 0;                        // InventorySlotId.entityId
    uint32_t slot_id_index_off = 0;                         // InventorySlotId.slotIndex
    uint32_t inv_size = 0;                                  // sizeof(Inventory)
    uint32_t inv_slots_off = 0;                             // Inventory.slots
    uint32_t inv_slot_stride = 0;                           // sizeof(ItemStack)
    uint32_t inv_slot_count = 0;                            // 8
    uint32_t inv_slot_id_off = 0;                           // ItemStack.id

    // Colour copies (v2): keen::ItemInfo's size and itemColorCombinationSetup's fields, from kiln.types.
    bool     colors_valid = false;
    uint32_t item_info_size = 0;                            // sizeof(keen::ItemInfo)
    uint32_t color_off[3]{};                                // ItemInfo.itemColorCombinationSetup.color0..2
    uint32_t color_is_set_off = 0;                          // ItemInfo.itemColorCombinationSetup.isSet

    // Preview colours: the stock preview's appearance records (docs/re/building.md 3.2.2), from sigdb. Valid only when the
    // geometry fits (apply_preview_colors checks it again).
    bool     preview_valid = false;
    uint32_t preview_record_stride = 0;                     // preview/prefix.stride: one record per resolved slot
    uint32_t preview_record_count = 0;                      // preview/selection.count (== slot_count)
    uint32_t preview_guid_off = 0;                          // record: the model's GUID (16 bytes, zero = no model)
    uint32_t preview_color_off[3]{};                        // record: color0..2
    uint32_t preview_flag_off = 0;                          // record: the 'has colours' byte
    // Body tints in previews (since 0.2.0-dev.33.18, char-1b-body): records 0..preview_body_count-1 are the body parts, which
    // the producer gives the character's {skin, eyebrow, eye} as colours 0..2 (body/slot.body_last + 1, docs/re/
    // character-editor-body.md 2.2). Set only with preview_valid and body_colors_valid; 0 = previews keep the game's.
    uint32_t preview_body_count = 0;

    // Body (since 0.2.0-dev.33.17). Hair and beard items: their VisualEquippedItems indices (kiln.types BodyPart_Hair and
    // BodyPart_Beard, checked against sigdb body/slot.hair and body/slot.beard).
    bool     body_items_valid = false;
    uint32_t body_slot_indices[2]{};                        // [0] hair, [1] beard -> engine VisualEquippedItems index
    // Remaining 13 humanoid body part slots (char-3-parts): VisualEquippedItems BodyPart_Head..BodyPart_Feet minus Hair and
    // Beard, resolved from kiln.types and checked against sigdb body/slot.body_last when present.
    bool     body_parts_valid = false;
    uint32_t body_part_slot_indices[kBodyPartSlotCount]{};  // [slot - KILN_VISUAL_BODY_HEAD] -> engine VisualEquippedItems index
    // The render worker's frame (client, body/EquipmentWorker): where its parameter block keeps the CharacterSetup and the
    // gradient registry, and where its frame holds the three body colours and the slot index (sigdb looks/worker.*).
    bool     body_colors_valid = false;
    bool     hair_colors_valid = false;
    uint32_t worker_setup_off = 0;                          // [r15 + this] CharacterSetup*
    uint32_t worker_gradients_off = 0;                      // [r15 + this] ColorGradientRegistry*
    uint32_t worker_skin_local = 0;                         // [rbp + this] skin colour (u32 keen::Color)
    uint32_t worker_eyebrow_local = 0;                      // [rsp + this] eyebrow colour
    uint32_t worker_eye_local = 0;                          // [rsp + this] eye colour
    uint32_t worker_slot_local = 0;                         // [rsp + this] the slot index (low byte)
    uint32_t worker_hair_slot = 0;                          // body/slot.hair (1)
    uint32_t worker_beard_slot = 0;                         // body/slot.beard (3)
};

// 16-byte template GUID in engine byte order.
struct VisualGuid {
    uint8_t b[16]{};

    bool is_zero() const {
        for (uint8_t v : b) {
            if (v != 0) return false;
        }
        return true;
    }
    bool operator==(const VisualGuid& o) const;
    bool operator!=(const VisualGuid& o) const { return !(*this == o); }
};

// Host-testable ECS operations for non-player server-side visual entity synchronization.
struct EntityVisualOps {
    bool (*copy_in)(uintptr_t addr, void* dst, size_t n, void* user) = nullptr;
    bool (*item_registry_find)(uint32_t item_id, const void* registry, const void** out_info, void* user) = nullptr;

    const void* (*read_equipment)(uint32_t entity_id, uint32_t* out_size, void* user) = nullptr;
    const void* (*read_player_state)(uint32_t entity_id, uint32_t* out_size, void* user) = nullptr;
    const void* (*read_ag_slots)(uint32_t entity_id, uint32_t* out_size, void* user) = nullptr;
    const void* (*read_despawn_link)(uint32_t entity_id, uint32_t* out_size, void* user) = nullptr;
    const void* (*read_hide)(uint32_t entity_id, uint32_t* out_size, void* user) = nullptr;
    const void* (*read_slot_selection)(uint32_t entity_id, uint32_t* out_size, void* user) = nullptr;
    const void* (*read_inventory)(uint32_t entity_id, uint32_t* out_size, void* user) = nullptr;

    uint32_t (*create_visual_entity)(uint32_t holder_id, const VisualGuid& guid, void* user) = nullptr;
    bool (*destroy_visual_entity)(uint32_t holder_id, uint32_t visual_entity_id, void* user) = nullptr;
    void* user = nullptr;
};

// Engine ResolvedVisualSlot (48 bytes; flat fields avoid ItemInstanceInfo 8-byte tail padding).
struct GameVisualSlot {
    uint64_t    slot_id;
    uint32_t    item_id;
    uint32_t    pide;
    uint32_t    state_mask;
    uint32_t    dye_palette_item_id;
    const void* item_info;
    const void* dye_item_info;
    uint64_t    reserved;
};
// kiln-game-value: sigdb @visuals/ResolveEquipmentVisuals.contract (48-byte entry stride 3*16) checked with kiln.types keen::ItemInstanceInfo
static_assert(sizeof(GameVisualSlot) == 48, "GameVisualSlot must match engine 48-byte stride");
// kiln-game-value: kiln.types keen::ItemInstanceInfo.itemId (verified at on_ready against ItemInstanceInfo size/offset)
static_assert(offsetof(GameVisualSlot, item_id) == 8, "item_id at +8");
// kiln-game-value: sigdb @visuals/ResolveEquipmentVisuals.contract (dye_palette_item_id at rsp+0x44 after 20-byte ItemInstanceInfo)
static_assert(offsetof(GameVisualSlot, dye_palette_item_id) == 20, "dye_palette_item_id at +20");
// kiln-game-value: sigdb @visuals/ResolveEquipmentVisuals.contract (item_info stored at rsp+0x48 -> slot+0x18)
static_assert(offsetof(GameVisualSlot, item_info) == 24, "item_info at +24");
// kiln-game-value: sigdb @visuals/ResolveEquipmentVisuals.contract (dye_item_info stored at rsp+0x50 -> xmm7 -> slot+0x20)
static_assert(offsetof(GameVisualSlot, dye_item_info) == 32, "dye_item_info at +32");

struct GameVisualSpan {
    GameVisualSlot* data;
    uint64_t        count;
};
// kiln-game-value: sigdb @visuals/ResolveEquipmentVisuals.contract (Span<ResolvedVisualSlot> { data*, u64 count })
static_assert(sizeof(GameVisualSpan) == 16, "GameVisualSpan must match engine Span");

// Guarded memory access and game calls (SEH on Windows, checked stubs in host unit tests).
struct VisualMemOps {
    bool (*copy_in)(uintptr_t addr, void* dst, size_t n, void* user) = nullptr;
    bool (*copy_out)(uintptr_t addr, const void* src, size_t n, void* user) = nullptr;
    bool (*current_entity_id)(const void* ctx, uint32_t* out_id, void* user) = nullptr;
    bool (*item_registry_find)(uint32_t item_id, const void* registry, const void** out_info, void* user) = nullptr;
    void* user = nullptr;
};

using ResolveEquipmentOrigFn = void (*)(void* out_slots, uint32_t* in_out_hide_mask,
                                        uint32_t* opt_out_blend_mask, const void* params, void* user);

struct EntityEffective {
    uint32_t           entity_id = 0;
    uint32_t           server_glider = 0; // the shared spawn excludes a host's local preview
    uint8_t            has_slot[KILN_VISUAL_SLOT_COUNT]{};
    bool               has_any_equipment = false;              // an equipment slot, or a body part/hair/beard ITEM or HIDE
    bool               has_body_colors = false;               // skin, eyebrow or eye colours
    bool               has_hair_colors = false;               // a hair or beard gradient
    bool               has_body_mask_item = false;            // custom hair or body-part ITEM (arms visuals.body_masks)
    KilnVisualOverride slots[KILN_VISUAL_SLOT_COUNT]{};
    KilnVisualColors   colors[KILN_VISUAL_SLOT_COUNT]{};    // the winner's colours (zero without KILN_VISUAL_FLAG_COLORS)
};

struct Snapshot {
    uint32_t                   active_entities = 0;
    uint32_t                   active_entries = 0;
    uint32_t                   body_color_entities = 0;   // entities with has_body_colors (the colour tap arms on > 0)
    uint32_t                   hair_color_entities = 0;   // entities with has_hair_colors (the gradient tap arms on > 0)
    uint32_t                   body_mask_entities = 0;    // entities with has_body_mask_item (body_masks hooks arm on > 0)
    std::vector<EntityEffective> entities; // sorted by entity_id

    const EntityEffective* find(uint32_t entity_id) const;
};

struct RawEntryKey {
    KilnOwner owner = 0;
    uint32_t  entity_id = 0;
    uint32_t  slot = 0;
    bool      local_preview = false;

    bool operator==(const RawEntryKey& o) const {
        return owner == o.owner && entity_id == o.entity_id && slot == o.slot && local_preview == o.local_preview;
    }
};

struct RawEntryKeyHash {
    size_t operator()(const RawEntryKey& k) const noexcept;
};

struct RawEntryValue {
    KilnVisualOverride data{};
    KilnVisualColors   colors{};
};

// Compares candidate winning override A against current best B.
// Precedence: LOCAL_PREVIEW layer > not BASE_LAYER > higher priority > higher owner (deterministic tiebreak).
bool wins_over(KilnOwner owner_a, const KilnVisualOverride& a, KilnOwner owner_b, const KilnVisualOverride& b);

struct EquipmentPending {
    bool            active = false;
    bool            body_only = false;  // no equipment override: the resolve only leaves the body tints for the preview
    EntityEffective ov{};
    uint32_t        orig_hide_mask = 0;
    uint32_t        orig_blend_mask = 0;
    // What the character's parts in mods' places hide and raise (body_places.cpp); placed_only: they are all there is.
    bool            placed_only = false;
    uint32_t        placed_hides = 0;
    uint32_t        placed_fits = 0;
    uint32_t        placed_entity = 0;

    // Takes the parts' masks out, for a second finish_equipment_visuals after this one. False: there are none.
    bool take_placed(EquipmentPending* out) {
        out->active = false;
        if (!active || !(placed_hides | placed_fits)) return false;
        *out = {};
        out->active = out->placed_only = true;
        out->placed_hides = placed_hides;
        out->placed_fits = placed_fits;
        out->placed_entity = placed_entity;
        placed_hides = placed_fits = 0;
        return true;
    }
};

// Kiln-owned copies of a real keen::ItemInfo with itemColorCombinationSetup replaced, one per (colour set, item registry),
// handed to the renderer as a resolved slot's dye pointer. Any thread (one mutex); a copy unused for kColorCopyGraceMs
// is freed. The clock is injectable for host tests.
class ColorCopies {
public:
    using ClockFn = uint64_t (*)();

    ColorCopies();
    ~ColorCopies();
    ColorCopies(const ColorCopies&) = delete;
    ColorCopies& operator=(const ColorCopies&) = delete;

    // The copy for `colors` under `registry`, made from `source` (a real ItemInfo) when there is none yet; nullptr when the
    // layout has no colour fields, the source cannot be read, or kMaxColorCopies copies are live.
    const void* acquire(const VisualLayout& layout, const VisualMemOps& mem, const KilnVisualColors& colors,
                        const void* registry, const void* source);
    void        reclaim();          // frees copies unused for kColorCopyGraceMs
    void        reset();            // frees every copy (tests and shutdown only: no resolve may be running)
    size_t      count() const;
    bool        hit_cap() const;
    // Refusals at the cap since the last report: true (with their number) the first time after one, then at most once per
    // kColorCopyCapLogEveryMs (what is refused in between is counted, not lost). A load of one atomic when there is
    // nothing to report; never allocates. The caller logs (this class does not know the log).
    bool        poll_cap_refusals(uint64_t* out_refused);
    void        set_clock(ClockFn fn);

private:
    struct Key {
        uint32_t    c0 = 0, c1 = 0, c2 = 0;
        const void* registry = nullptr;
        bool operator==(const Key& o) const {
            return c0 == o.c0 && c1 == o.c1 && c2 == o.c2 && registry == o.registry;
        }
    };
    struct KeyHash {
        size_t operator()(const Key& k) const noexcept;
    };
    struct Copy {
        uint8_t* bytes = nullptr;
        uint64_t last_used_ms = 0;
    };

    void reclaim_locked(uint64_t now);

    mutable std::mutex                     mu_;
    std::unordered_map<Key, Copy, KeyHash> copies_;
    uint64_t                               last_reclaim_ms_ = 0;
    bool                                   hit_cap_ = false;
    std::atomic<uint64_t>                  refused_{0};         // acquire() calls refused at the cap since the last report
    uint64_t                               last_cap_report_ms_ = 0;
    bool                                   cap_reported_ = false;
    std::atomic<ClockFn>                   clock_;
};

class Store;
// Preview colours. The equipment screen's paper doll and kiln.preview draw each worn piece from an appearance record that
// the game's AppearancePrefix makes from the resolved slots' item and dye *ids* (a dye copy never reaches it). The
// ResolveEquipmentVisuals hook leaves, per thread, the colours it drew into slots; the AppearancePrefix hook then calls
// apply_preview_colors with the record buffer and the array it was given. A slot is patched only when the array is the one
// that resolve filled, its item and dye pointers are still the ones it left, the colours still win, and its record draws a model. The stash is used
// once (and every resolve on the thread starts it empty), so a preview that did not come from a coloured resolve is never
// touched. Body tints (layout.preview_body_count > 0): the entity's skin, eyebrow and eye colours (the ones
// Store::apply_body_colors draws in the world) go to the body records 0..preview_body_count-1 that draw a model and that
// the producer already gave colours (its flag set: it had a CharacterSetup), each colour the entity sets and no other.
// Returns the number of records patched. Allocates nothing.
uint32_t apply_preview_colors(const Store& store, const VisualLayout& layout, const VisualMemOps& mem,
                              uintptr_t out_records, const void* selections);
// Drops this thread's stash without writing (the call that follows the resolve was not AppearancePrefix's).
void discard_preview_colors();

// The body taps (client render worker, since 0.2.0-dev.33.17). Host-testable: the live service passes the mid link's registers.
struct BodyTapOps {
    bool (*copy_in)(uintptr_t addr, void* dst, size_t n, void* user) = nullptr;
    bool (*copy_out)(uintptr_t addr, const void* src, size_t n, void* user) = nullptr;
    bool (*current_entity_id)(const void* ctx, uint32_t* out_id, void* user) = nullptr;
    // body/GradientLookup(registry, colorPresetId) -> texture handle (0 when the colour has none)
    uint32_t (*gradient_lookup)(const void* registry, uint32_t color_id, void* user) = nullptr;
    void* user = nullptr;
};

class Store {
public:
    Store();
    ~Store();
    Store(const Store&) = delete;
    Store& operator=(const Store&) = delete;

    KilnResult set(KilnOwner owner, const KilnVisualOverride* entry);
    KilnResult set_batch(KilnOwner owner, const KilnVisualOverride* entries, uint32_t count);
    KilnResult set_ex(KilnOwner owner, const KilnVisualOverride* entry, const KilnVisualColors* colors);
    KilnResult set_batch_ex(KilnOwner owner, const KilnVisualOverride* entries, const KilnVisualColors* colors,
                            uint32_t count);
    KilnResult clear_slot(KilnOwner owner, uint32_t entity_id, uint32_t slot, uint32_t flags);
    KilnResult clear_entity(KilnOwner owner, uint32_t entity_id, uint32_t flags);
    KilnResult clear_owner(KilnOwner owner);
    void       retire_owner(KilnOwner owner);
    void       reset_all();

    KilnResult get_effective(uint32_t entity_id, uint32_t slot, KilnVisualOverride* out) const;
    KilnResult get_effective_ex(uint32_t entity_id, uint32_t slot, KilnVisualOverride* out, KilnVisualColors* out_colors) const;
    void       get_counts(uint32_t* out_entities, uint32_t* out_entries) const;
    uint32_t   active_count() const { return active_count_.load(std::memory_order_acquire); }

    // Parts in mods' places hide body parts and raise fits beside the overrides: asked per character in the resolve.
    // Set once, before the hooks arm.
    using PlacedMasksFn = bool (*)(uint32_t entity_id, uint32_t* hides, uint32_t* fits, void* user);
    // `added` is told afterwards which of those slots only the parts hide: nothing the character wears does.
    using PlacedAddedFn = void (*)(uint32_t entity_id, uint32_t slots, void* user);
    void set_placed_masks(PlacedMasksFn fn, void* user, PlacedAddedFn added = nullptr) {
        placed_masks_user_ = user;
        placed_added_ = added;
        placed_masks_.store(fn, std::memory_order_release);
    }

    void       set_hook_status(bool eq_installed, bool glider_installed, const char* detail);
    KilnResult status(KilnVisualsStatus* out) const;

    bool prepare_equipment_visuals(const VisualLayout& layout, const VisualMemOps& mem,
                                   void* out_slots_ptr, uint32_t* in_out_hide_mask,
                                   uint32_t* opt_out_blend_mask, const void* params,
                                   EquipmentPending* out_pending) const;

    void finish_equipment_visuals(const VisualLayout& layout, const VisualMemOps& mem,
                                  void* out_slots_ptr, uint32_t* in_out_hide_mask,
                                  uint32_t* opt_out_blend_mask, const void* params,
                                  const EquipmentPending& pending) const;

    void apply_equipment_visuals(const VisualLayout& layout, const VisualMemOps& mem,
                                 void* out_slots_ptr, uint32_t* in_out_hide_mask,
                                 uint32_t* opt_out_blend_mask, const void* params,
                                 ResolveEquipmentOrigFn call_orig, void* orig_user) const;

    void apply_glider_spawn(const VisualLayout& layout, const VisualMemOps& mem,
                            uintptr_t rsi_iter, uintptr_t* in_out_rax_item_info) const;

    // Body colours (the worker's colour tap, after its three colour preset lookups): for the row's entity, the skin, eyebrow
    // and eye colours of its winning KILN_VISUAL_SKIN / EYEBROWS / EYES entries go into the worker's frame. `block` is the
    // worker's parameter block (r15), `rbp` and `rsp` its frame. Returns a mask of the colours written (1 skin, 2 eyebrow,
    // 4 eye); 0 when the entity has none, has no CharacterSetup, or memory does not read.
    uint32_t apply_body_colors(const VisualLayout& layout, const BodyTapOps& ops, uintptr_t block, uintptr_t rbp,
                               uintptr_t rsp) const;
    // Hair and beard gradient (the worker's gradient tap, after body/GradientLookup): for the row's entity and the slot the
    // frame names (hair or beard), the winning entry's gradient colour (color1) replaces *in_out_handle with that colour's
    // texture. True when it did.
    bool apply_hair_gradient(const VisualLayout& layout, const BodyTapOps& ops, uintptr_t block, uintptr_t rsp,
                             uint32_t* in_out_handle) const;
    uint32_t body_color_entities() const { return body_color_entities_.load(std::memory_order_acquire); }
    uint32_t hair_color_entities() const { return hair_color_entities_.load(std::memory_order_acquire); }
    uint32_t body_mask_entities() const { return body_mask_entities_.load(std::memory_order_acquire); }

    // Current colours and other effective entries for one entity, from one snapshot.
    bool copy_entity_effective(uint32_t entity_id, EntityEffective* out) const;

    // Copies all entities with at least one equipment-slot override from the current RCU snapshot.
    void copy_equipment_entities(std::vector<EntityEffective>* out) const;

    // The colour copies handed to the renderer (host tests: count, clock, reclaim).
    ColorCopies&       color_copies() const { return colors_; }

private:
    static constexpr uint32_t kHazardSlots = 256;

    class ReadGuard {
    public:
        explicit ReadGuard(const Store* s);
        ~ReadGuard();
        ReadGuard(const ReadGuard&) = delete;
        ReadGuard& operator=(const ReadGuard&) = delete;
        const Snapshot* get() const { return snap_; }
    private:
        const Store*    store_ = nullptr;
        const Snapshot* snap_ = nullptr;
        uint32_t        slot_ = 0;
    };

    KilnResult set_one(KilnOwner owner, const KilnVisualOverride* entry, const KilnVisualColors* colors, bool ex);
    KilnResult set_many(KilnOwner owner, const KilnVisualOverride* entries, const KilnVisualColors* colors, uint32_t count,
                        bool ex);
    void store_entry_locked(KilnOwner owner, const KilnVisualOverride& e, const KilnVisualColors* colors, bool* changed);
    void rebuild_and_publish_locked();
    void reclaim_retired_locked();
    bool copy_effective_slot(uint32_t entity_id, uint32_t slot, KilnVisualOverride* out, KilnVisualColors* out_colors) const;

    mutable std::mutex                                              mu_;
    std::unordered_map<RawEntryKey, RawEntryValue, RawEntryKeyHash> entries_;
    std::unordered_set<KilnOwner>                                   retired_owners_;
    std::vector<const Snapshot*>                                    retired_;

    std::atomic<const Snapshot*>      snapshot_{nullptr};
    std::atomic<uint32_t>             active_count_{0};
    std::atomic<uint32_t>             body_color_entities_{0};
    std::atomic<uint32_t>             hair_color_entities_{0};
    std::atomic<uint32_t>             body_mask_entities_{0};
    std::atomic<PlacedMasksFn>        placed_masks_{nullptr};
    void*                             placed_masks_user_ = nullptr;
    PlacedAddedFn                     placed_added_ = nullptr;
    mutable std::atomic<uintptr_t>    hazards_[kHazardSlots]{};
    mutable std::atomic<uint32_t>     hazard_cursor_{0};

    mutable ColorCopies colors_;

    mutable std::mutex status_mu_;
    bool               equipment_hook_installed_ = false;
    bool               glider_hook_installed_ = false;
    char               detail_[128]{};
};

// Reconciles server-side visual entities (e.g., MainHand weapons, Shield, rigid headgear) for non-player
// characters that lack Equipment + PlayerState (such as villagers and NPCs) so vanilla and Kiln clients
// render held items attached to AnimationGraphSlotComponent via SlotAttachment.
// Single-threaded: called only from the server world's kiln_visuals_entities SYSTEM program.
class EntityVisualTracker {
public:
    static constexpr uint32_t kMaxSpawnAttempts = 3;

    void reconcile(const Store& store, const VisualLayout& layout, const EntityVisualOps& ops,
                   const void* item_registry, uint64_t world_session);
    void reset();

    size_t   tracked_count() const { return tracked_.size(); }
    uint32_t spawned_entity_for(uint32_t holder_id, uint32_t slot) const;

private:
    struct TrackedKey {
        uint32_t holder_id = 0;
        uint32_t slot = 0;

        bool operator==(const TrackedKey& o) const {
            return holder_id == o.holder_id && slot == o.slot;
        }
    };

    struct TrackedKeyHash {
        size_t operator()(const TrackedKey& k) const noexcept {
            return (static_cast<size_t>(k.holder_id) << 4) ^ static_cast<size_t>(k.slot);
        }
    };

    struct TrackedVisual {
        uint32_t   spawned_id = 0;
        uint32_t   item_id = 0;
        VisualGuid guid{};
        uint64_t   created_step = 0;
        bool       seen_alive = false;
        bool       failed = false;
        uint32_t   attempts = 0;
    };

    struct DesiredVisual {
        uint32_t   item_id = 0;
        VisualGuid guid{};
    };

    std::unordered_map<TrackedKey, TrackedVisual, TrackedKeyHash> tracked_;
    std::vector<EntityEffective>                                  scratch_entities_;
    uint64_t                                                      last_session_ = 0;
    uint64_t                                                      step_ = 0;
};

} // namespace kvis

#endif // KILN_VISUALS_CORE_H
