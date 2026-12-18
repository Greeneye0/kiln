// SPDX-License-Identifier: MIT
// kiln.abilities item_use (since 0.2.0-dev.30.3): the decisions and layouts of an item used from a player's slot, kept
// apart from the game so the host tests run them (tests/item_use_test.cpp). abilities.cpp's t_item_use reads the game
// (the slot through kiln.items, Actor and ActorInput through GetComponent) and calls these.
//
// What the game does for a hand use (docs/re/player-state.md "Eating, drinking and other consumables", docs/re/abilities.md
// section 4): player_control_action_sequence calls TriggerSequence (0x369d0) with the item's sequence (ItemInfo.sequences[]
// with triggeredBy Primary) and puts the slot and the item into ActorInput.triggerContext.usedItem; actor_simulation_start
// takes the context in the same step. The sequence's consume event then reads Actor.currentAction.triggerContext.usedItem:
// actor_apply_buff removes one item from that slot in a transaction and applies the buff with the item (its impactValues and
// time), the spawn path (potions) does the same for SpawnImpact / SpawnEntityEvent. kiln.playerstate's lab_use_item has
// done exactly this on spawned player characters since 0.2.0-dev.27 (5 mushrooms to 4, the buff in the food slot).
// The cost item (since 0.2.0-dev.31.5, GitHub #118): the game's hand use of an item sequence with no costOverride writes
// the slot and the item as costItem as well as usedItem (0x36b60; with a costOverride 0x36ce0 writes the override as the
// cost), and PayUsageCost reads costItem (actor_pay_usage_cost 0x45360 -> 0x40d00): the costs from the item's own
// impactValues (a scroll's ManaCost) and, with consume, the item taken from costItem's slot (the repair kit's only
// consume). KILN_ITEM_USE_COST_ITEM asks for that write (docs/re/abilities.md "The cost item of an item use").
// The item instance and the entity tags (since 0.2.0-dev.33.17, kiln#339): the game's writers copy the slot's whole
// ItemInstanceInfo (slot, item, pide: the gear item's entity, stateMask: its ItemState bits), and a weapon's damage reads
// the item's level through the pide (a sword with none hits as level 1); the game's triggers also put the entry's entity
// tags into the context, which an attack's hit events require (item_tags.h). Both are written here when the reflection
// has them.
#pragma once
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string_view>

#include "services/kiln_abilities.h"
#include "services/kiln_types.h"

namespace kab::use {

// The states a hand use does not start from, besides a running sequence (keen::actor::StateFlag names; a name this build's
// reflection does not have is skipped). Kiln's own choice: the gate the game's input path checks (0xb1410) is not traced.
inline constexpr const char* kBusyStates[] = {"Spawning",           "Sleeping", "Sitting",        "PlayingInstrument",
                                              "Climbing",           "ClimbingTransition", "Attached", "AttachedToHook",
                                              "HangGliding",        "HeadDiving",         "IsFishing"};

// What item_use needs from this build's reflection (kiln.types), resolved once.
struct Layout {
    int64_t used_slot = -1;  // ActorInput.triggerContext.usedItem.slotId (InventorySlotId, 8 bytes)
    int64_t used_item = -1;  // ActorInput.triggerContext.usedItem.itemId (4 bytes)
    int64_t cost_slot = -1;  // ActorInput.triggerContext.costItem.slotId (8 bytes); -1: not in this build's reflection, so
    int64_t cost_item = -1;  // ...costItem.itemId (4 bytes); KILN_ITEM_USE_COST_ITEM is unavailable (the rest works)
    int64_t ammo_slot = -1;  // ActorInput.triggerContext.usedAmmunition.slotId (8 bytes; since 0.2.0-dev.33.3); -1: not in this
    int64_t ammo_item = -1;  // build's reflection, so KILN_SEQUENCE_USE_AMMUNITION is unavailable (...usedAmmunition.itemId)
    // since 0.2.0-dev.33.17 (kiln#339), each optional (-1: not in this build's reflection, left as the trigger cleared it):
    // ItemInstanceInfo.pide (4 bytes) and .stateMask (2 bytes) of usedItem, costItem and usedAmmunition
    int64_t used_pide = -1, used_state = -1, cost_pide = -1, cost_state = -1, ammo_pide = -1, ammo_state = -1;
    int64_t tags = -1;       // ActorInput.triggerContext.entityTags (16-byte entries); -1: none, no tags are written
    uint32_t tag_slots = 0;  // its entries (8)
    int64_t pending = -1;    // ActorInput.triggerContext.sequenceRuntimeId.sequenceId (4 bytes): a trigger waiting for the step
    int64_t context = -1;    // ActorInput.triggerContext, and its size: what actor_clear_input clears (abort())
    uint32_t context_size = 0;
    int64_t state = -1;      // Actor.currentState (8 bytes; BaseActor holds it)
    int64_t running = -1;    // Actor.sequenceRuntimeId.sequenceId (4 bytes): the sequence playing (0: none)
    int dead = -1, ready = -1;  // StateFlag.Dead, StateFlag.IsReadyForGameplay (bit numbers)
    uint64_t busy = 0;          // the kBusyStates bits
    int64_t primary = -1;       // ActionSequenceTrigger.Primary
    bool ok() const {
        return used_slot >= 0 && used_item >= 0 && pending >= 0 && context >= 0 && context_size > 0 && state >= 0 &&
               running >= 0 && dead >= 0 && ready >= 0 && primary >= 0;
    }
};

// The entity tags a trigger gets (item_tags.h derives them; write_tags puts them in the context).
struct EntityTags {
    static constexpr uint32_t kMax = 8;  // the context's StaticArray<EntityTagReferenceEntry,8>
    uint8_t tag[kMax][16] = {};
    uint32_t count = 0;
};

inline KilnStr kstr(const char* s) { return KilnStr{s, std::strlen(s)}; }
inline bool same(KilnStr a, std::string_view b) { return a.ptr && a.len == b.size() && std::memcmp(a.ptr, b.data(), b.size()) == 0; }

// A type with its typedefs taken off; null when it cannot be read.
inline const KilnType* strip(const KilnTypesApi* t, const KilnType* ty, KilnTypeInfo* info = nullptr) {
    for (int i = 0; ty && i < 8; ++i) {
        KilnTypeInfo ti{};
        ti.size = sizeof ti;
        if (t->type_info(ty, &ti) != KILN_OK) return nullptr;
        if (ti.kind != KILN_TYPE_TYPEDEF) {
            if (info) *info = ti;
            return ty;
        }
        ty = ti.inner;
    }
    return nullptr;
}

// A field of a struct, its base classes included (a base sits at offset 0 of the struct, as equip.cpp reads currentState).
inline bool find_field(const KilnTypesApi* t, const KilnType* st, std::string_view name, KilnTypeField* out) {
    for (int depth = 0; st && depth < 8; ++depth) {
        KilnTypeInfo ti{};
        st = strip(t, st, &ti);
        if (!st || ti.kind != KILN_TYPE_STRUCT) return false;
        for (uint32_t i = 0; i < ti.field_count; ++i) {
            KilnTypeField f{};
            if (t->type_field(st, i, &f) == KILN_OK && same(f.name, name)) {
                *out = f;
                return true;
            }
        }
        st = ti.inner;
    }
    return false;
}

// The offset of a dotted field path ("triggerContext.usedItem.slotId") in the named type, and the last field's size (and
// type); -1 when a part is missing.
inline int64_t field_path(const KilnTypesApi* t, const char* type, std::string_view path, uint32_t* size,
                          const KilnType** type_out = nullptr) {
    const KilnType* ty = t->type_by_name(kstr(type));
    if (!ty) return -1;
    int64_t off = 0;
    while (!path.empty()) {
        const size_t dot = path.find('.');
        const std::string_view part = path.substr(0, dot);
        KilnTypeField f{};
        if (!find_field(t, ty, part, &f)) return -1;
        off += static_cast<int64_t>(f.offset);
        ty = f.type;
        path = dot == std::string_view::npos ? std::string_view{} : path.substr(dot + 1);
    }
    KilnTypeInfo ti{};
    if (!strip(t, ty, &ti)) return -1;
    if (size) *size = ti.type_size;
    if (type_out) *type_out = ty;
    return off;
}

// A value of the named enum; -1 when the enum or the name is missing.
inline int64_t enum_value(const KilnTypesApi* t, const char* type, std::string_view name) {
    KilnTypeInfo ti{};
    const KilnType* ty = strip(t, t->type_by_name(kstr(type)), &ti);
    if (!ty) return -1;
    for (uint32_t i = 0; i < ti.field_count; ++i) {
        KilnStr n{};
        int64_t v = 0;
        if (t->type_enum(ty, i, &n, &v) == KILN_OK && same(n, name)) return v;
    }
    return -1;
}

// Fills *L from kiln.types. False with a reason when something item_use needs is not in this build's reflection.
inline bool resolve(const KilnTypesApi* t, Layout* L, char* why, size_t cap) {
    if (!t) return std::snprintf(why, cap, "kiln.types is not loaded"), false;
    uint32_t n = 0;
    L->used_slot = field_path(t, "keen::ecs::ActorInput", "triggerContext.usedItem.slotId", &n);
    if (L->used_slot < 0 || n != 8) return std::snprintf(why, cap, "ActorInput.triggerContext.usedItem.slotId is not in this build's reflection"), false;
    L->used_item = field_path(t, "keen::ecs::ActorInput", "triggerContext.usedItem.itemId", &n);
    if (L->used_item < 0 || n != 4) return std::snprintf(why, cap, "ActorInput.triggerContext.usedItem.itemId is not in this build's reflection"), false;
    // the cost item is optional: without it only KILN_ITEM_USE_COST_ITEM is unavailable
    uint32_t cs = 0, ci = 0;
    L->cost_slot = field_path(t, "keen::ecs::ActorInput", "triggerContext.costItem.slotId", &cs);
    L->cost_item = field_path(t, "keen::ecs::ActorInput", "triggerContext.costItem.itemId", &ci);
    if (L->cost_slot < 0 || cs != 8 || L->cost_item < 0 || ci != 4) L->cost_slot = L->cost_item = -1;
    L->pending = field_path(t, "keen::ecs::ActorInput", "triggerContext.sequenceRuntimeId.sequenceId", &n);
    if (L->pending < 0 || n != 4)
        return std::snprintf(why, cap, "ActorInput.triggerContext.sequenceRuntimeId.sequenceId is not in this build's reflection"), false;
    L->context = field_path(t, "keen::ecs::ActorInput", "triggerContext", &L->context_size);
    // the used item and the pending id must lie inside the context abort_trigger() clears
    const auto inside = [&](int64_t off, int64_t size) {
        return off >= L->context && off + size <= L->context + static_cast<int64_t>(L->context_size);
    };
    if (L->context < 0 || L->context_size == 0 || !inside(L->used_slot, 8) || !inside(L->used_item, 4) || !inside(L->pending, 4))
        return std::snprintf(why, cap, "ActorInput.triggerContext is not in this build's reflection"), false;
    if (L->cost_slot >= 0 && (!inside(L->cost_slot, 8) || !inside(L->cost_item, 4))) L->cost_slot = L->cost_item = -1;
    // the ammunition (since 0.2.0-dev.33.3, sequence_play_used) is optional too
    uint32_t as = 0, ai = 0;
    L->ammo_slot = field_path(t, "keen::ecs::ActorInput", "triggerContext.usedAmmunition.slotId", &as);
    L->ammo_item = field_path(t, "keen::ecs::ActorInput", "triggerContext.usedAmmunition.itemId", &ai);
    if (L->ammo_slot < 0 || as != 8 || L->ammo_item < 0 || ai != 4 || !inside(L->ammo_slot, 8) || !inside(L->ammo_item, 4))
        L->ammo_slot = L->ammo_item = -1;
    // the item instance and the entity tags (since 0.2.0-dev.33.17, kiln#339): optional, each on its own
    const auto opt = [&](const char* path, uint32_t want) {
        uint32_t sz = 0;
        const int64_t off = field_path(t, "keen::ecs::ActorInput", path, &sz);
        return off >= 0 && sz == want && inside(off, want) ? off : int64_t{-1};
    };
    L->used_pide = opt("triggerContext.usedItem.pide", 4), L->used_state = opt("triggerContext.usedItem.stateMask", 2);
    L->cost_pide = opt("triggerContext.costItem.pide", 4), L->cost_state = opt("triggerContext.costItem.stateMask", 2);
    L->ammo_pide = opt("triggerContext.usedAmmunition.pide", 4), L->ammo_state = opt("triggerContext.usedAmmunition.stateMask", 2);
    uint32_t ts = 0;
    L->tags = field_path(t, "keen::ecs::ActorInput", "triggerContext.entityTags", &ts);
    L->tag_slots = ts / 16;
    if (L->tags < 0 || ts == 0 || ts % 16 != 0 || ts / 16 > EntityTags::kMax || !inside(L->tags, ts)) L->tags = -1, L->tag_slots = 0;
    L->state = field_path(t, "keen::ecs::Actor", "currentState", &n);
    if (L->state < 0 || n != 8) return std::snprintf(why, cap, "Actor.currentState is not in this build's reflection"), false;
    L->running = field_path(t, "keen::ecs::Actor", "sequenceRuntimeId.sequenceId", &n);
    if (L->running < 0 || n != 4) return std::snprintf(why, cap, "Actor.sequenceRuntimeId.sequenceId is not in this build's reflection"), false;
    const int64_t dead = enum_value(t, "keen::actor::StateFlag", "Dead");
    const int64_t ready = enum_value(t, "keen::actor::StateFlag", "IsReadyForGameplay");
    if (dead < 0 || dead > 63 || ready < 0 || ready > 63)
        return std::snprintf(why, cap, "StateFlag.Dead or StateFlag.IsReadyForGameplay is not in this build's reflection"), false;
    L->dead = static_cast<int>(dead);
    L->ready = static_cast<int>(ready);
    L->busy = 0;
    for (const char* s : kBusyStates) {
        const int64_t b = enum_value(t, "keen::actor::StateFlag", s);
        if (b >= 0 && b < 64) L->busy |= 1ull << b;
    }
    L->primary = enum_value(t, "keen::actor::ActionSequenceTrigger", "Primary");
    if (L->primary < 0 || L->primary > 0xFFFF)
        return std::snprintf(why, cap, "ActionSequenceTrigger.Primary is not in this build's reflection"), false;
    return true;
}

// What the call found in the game.
struct Facts {
    bool own_slot = false;   // the slot is one of the entity's inventories (kiln.items read)
    bool player = false;     // those inventories are a player's (InventorySetup IsPlayer)
    uint32_t item = 0;       // the slot's stack now
    uint32_t count = 0;
    uint32_t expected = 0;   // KilnItemUse.item
    uint32_t pide = 0;       // its item entity (gear; KilnItemsSlot.pide) and ItemState bits (KilnItemsSlot.state)
    uint16_t item_state = 0;
    uint64_t state = 0;      // Actor.currentState
    uint32_t running = 0;    // Actor.sequenceRuntimeId.sequenceId (0: none)
    uint32_t pending = 0;    // ActorInput.triggerContext.sequenceRuntimeId.sequenceId (0: no trigger waits for the step)
};

// KILN_ITEM_USE_*: the slot first (the caller's mistakes), then the player (what changes from step to step).
inline uint32_t verdict(const Facts& f, const Layout& L) {
    if (!f.own_slot) return KILN_ITEM_USE_NOT_OWN_SLOT;
    if (f.item == 0 || f.count == 0) return KILN_ITEM_USE_EMPTY_SLOT;
    if (f.item != f.expected) return KILN_ITEM_USE_OTHER_ITEM;
    if (!f.player) return KILN_ITEM_USE_NOT_A_PLAYER;
    if (f.state & (1ull << L.dead)) return KILN_ITEM_USE_DEAD;
    if (!(f.state & (1ull << L.ready))) return KILN_ITEM_USE_NOT_READY;
    // a trigger already waiting (another item_use or sequence_play this step, or one the game queued after
    // actor_clear_input) would be replaced by this one: the first caller was told STARTED
    if (f.running != 0 || f.pending != 0 || (f.state & L.busy)) return KILN_ITEM_USE_BUSY;
    return KILN_ITEM_USE_STARTED;
}

// KilnItemUse's own checks (KILN_OK or KILN_ERR_INVALID_ARGUMENT); clears the outputs.
inline KilnResult check_request(KilnItemUse* u) {
    if (!u || u->size < sizeof(KilnItemUse)) return KILN_ERR_INVALID_ARGUMENT;
    u->status = KILN_ITEM_USE_STARTED;
    u->count = 0;
    u->trigger_time = 0;
    if (!u->entity || !u->slot || !u->item || !u->sequence || (u->flags & ~uint32_t{KILN_ITEM_USE_COST_ITEM}))
        return KILN_ERR_INVALID_ARGUMENT;
    return KILN_OK;
}

// One ItemInstanceInfo's pide and stateMask, where the reflection has them.
inline void write_instance(uint8_t* actor_input, int64_t pide_at, int64_t state_at, uint32_t pide, uint16_t state) {
    if (pide_at >= 0) std::memcpy(actor_input + pide_at, &pide, sizeof pide);
    if (state_at >= 0) std::memcpy(actor_input + state_at, &state, sizeof state);
}

// The used item into a trigger context TriggerSequence has just written (it clears the context first), and with cost the
// same item as costItem (the hand use's 0x36b60). Since 0.2.0-dev.33.17 (kiln#339) the whole instance, as the game's
// writers copy it: the slot's item entity (pide; 0 for a stack item) and its ItemState bits (stateMask). The caller
// checked L.cost_slot for cost and guards the writes.
inline void write_used(uint8_t* actor_input, const Layout& L, uint64_t slot, uint32_t item, bool cost = false, uint32_t pide = 0,
                       uint16_t state = 0) {
    std::memcpy(actor_input + L.used_slot, &slot, sizeof slot);
    std::memcpy(actor_input + L.used_item, &item, sizeof item);
    write_instance(actor_input, L.used_pide, L.used_state, pide, state);
    if (cost && L.cost_slot >= 0) {
        std::memcpy(actor_input + L.cost_slot, &slot, sizeof slot);
        std::memcpy(actor_input + L.cost_item, &item, sizeof item);
        write_instance(actor_input, L.cost_pide, L.cost_state, pide, state);
    }
}

// The entity tags into a trigger context TriggerSequence has just cleared, in order (the game's 0x373b0 on an empty list).
// Nothing without the field in the reflection. The caller guards the write.
inline void write_tags(uint8_t* actor_input, const Layout& L, const EntityTags& t) {
    if (L.tags < 0) return;
    const uint32_t n = t.count < L.tag_slots ? t.count : L.tag_slots;
    for (uint32_t i = 0; i < n; ++i) std::memcpy(actor_input + L.tags + 16 * static_cast<int64_t>(i), t.tag[i], 16);
}

// ---- sequence_play_used (since 0.2.0-dev.33.3, ask S): a sequence with a real used item (and ammunition) from an actor's own
// inventory, any actor (a villager's bow shot). The same slot checks as item_use, no player check: the game's consume path
// needs a real item in the context, not a player (docs/re/villager-ranged.md).

// One slot as kiln.items read it.
struct SlotFacts {
    bool own_slot = false;  // the slot is one of the entity's inventories
    uint32_t item = 0;      // its stack now
    uint32_t count = 0;
    uint32_t expected = 0;  // the request's item
    uint32_t pide = 0;      // its item entity (gear) and ItemState bits, as Facts
    uint16_t item_state = 0;
};

// What sequence_play_used found in the game.
struct ActorFacts {
    SlotFacts used, ammo;
    bool with_ammo = false;  // KILN_SEQUENCE_USE_AMMUNITION
    bool actor = false;      // an Actor and an ActorInput large enough for the layout
    uint64_t state = 0;      // Actor.currentState
    uint32_t pending = 0;    // a trigger waiting for this step (0: none)
};

inline uint32_t slot_verdict(const SlotFacts& s, uint32_t not_own, uint32_t empty, uint32_t other) {
    if (!s.own_slot) return not_own;
    if (s.item == 0 || s.count == 0) return empty;
    if (s.item != s.expected) return other;
    return KILN_ITEM_USE_STARTED;
}

// KILN_ITEM_USE_*: the slots first (the caller's mistakes), then the actor (what changes from step to step). A running
// sequence is the trigger's business (sequence_play's rule): only a trigger already waiting for this step is BUSY, since
// this one would replace it after its caller was told it started.
inline uint32_t actor_verdict(const ActorFacts& f, const Layout& L) {
    if (const uint32_t v = slot_verdict(f.used, KILN_ITEM_USE_NOT_OWN_SLOT, KILN_ITEM_USE_EMPTY_SLOT, KILN_ITEM_USE_OTHER_ITEM);
        v != KILN_ITEM_USE_STARTED)
        return v;
    if (f.with_ammo)
        if (const uint32_t v = slot_verdict(f.ammo, KILN_ITEM_USE_AMMO_NOT_OWN_SLOT, KILN_ITEM_USE_AMMO_EMPTY_SLOT,
                                            KILN_ITEM_USE_AMMO_OTHER_ITEM);
            v != KILN_ITEM_USE_STARTED)
            return v;
    if (!f.actor) return KILN_ITEM_USE_NOT_A_PLAYER;
    if (f.state & (1ull << L.dead)) return KILN_ITEM_USE_DEAD;
    if (f.pending != 0) return KILN_ITEM_USE_BUSY;
    return KILN_ITEM_USE_STARTED;
}

inline constexpr uint32_t kSeqUseFlags = KILN_SEQUENCE_USE_COST_ITEM | KILN_SEQUENCE_USE_AMMUNITION;
inline constexpr uint32_t kSeqUseHold = KILN_SEQUENCE_FLAG_HOLD;

// KilnSequenceUse's own checks (KILN_OK or KILN_ERR_INVALID_ARGUMENT); clears the outputs.
inline KilnResult check_sequence_use(KilnSequenceUse* u) {
    if (!u || u->size < sizeof(KilnSequenceUse)) return KILN_ERR_INVALID_ARGUMENT;
    u->status = KILN_ITEM_USE_STARTED;
    u->count = u->ammo_count = 0;
    u->trigger_time = 0;
    const uint32_t trigger = u->trigger & 0xffffu, tflags = u->trigger & ~0xffffu;
    if (!u->entity || !u->used_slot || !u->used_item || !u->sequence || (u->flags & ~kSeqUseFlags) ||
        (trigger != KILN_SEQUENCE_TRIGGER_EXTERNAL && trigger != KILN_SEQUENCE_TRIGGER_ABORT_OVERRIDE) || (tflags & ~kSeqUseHold))
        return KILN_ERR_INVALID_ARGUMENT;
    if ((u->flags & KILN_SEQUENCE_USE_AMMUNITION) && (!u->ammo_slot || !u->ammo_item)) return KILN_ERR_INVALID_ARGUMENT;
    return KILN_OK;
}

// The ammunition into a trigger context TriggerSequence has just written (after write_used), its instance too (since
// 0.2.0-dev.33.17). The caller checked L.ammo_slot and guards the writes.
inline void write_ammo(uint8_t* actor_input, const Layout& L, uint64_t slot, uint32_t item, uint32_t pide = 0, uint16_t state = 0) {
    std::memcpy(actor_input + L.ammo_slot, &slot, sizeof slot);
    std::memcpy(actor_input + L.ammo_item, &item, sizeof item);
    write_instance(actor_input, L.ammo_pide, L.ammo_state, pide, state);
}

// Takes back a trigger that did not get its used item: the context cleared as actor_clear_input clears it, so
// actor_simulation_start finds nothing to start (a consuming sequence with no used item takes the server down). Only
// called when no trigger waited before the call (verdict), so nothing of anyone else's is cleared. The caller guards it.
inline void abort_trigger(uint8_t* actor_input, const Layout& L) {
    std::memset(actor_input + L.context, 0, L.context_size);
}

}  // namespace kab::use
