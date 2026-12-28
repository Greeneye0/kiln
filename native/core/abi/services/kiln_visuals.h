/* SPDX-License-Identifier: MIT
 * kiln.visuals v1 (in-core/service plugin, since 0.2.0-dev.32.30): entity equipment and glider visual override
 * registry and hooks for armor/shield/mainhand transmog, mask recomputation, and glider spawn template substitution.
 * v2 (since 0.2.0-dev.32.35): custom tint colours (KilnVisualColors, set_ex / set_batch_ex / get_effective_ex at the
 * table's tail), KILN_VISUAL_KEEP (keep the worn item, change only its dye or colours) and KILN_VISUAL_FLAG_BASE_LAYER.
 * Since 0.2.0-dev.33.3 (version still 2; check header.size): creature_attachments lists a creature's rigid
 * attachment children (weapons, lanterns) for Kiln.Visuals' CreatureAttachments.
 * At 120 bytes v2 also exposes timed client visibility for independent creature models.
 * At 128 bytes v2 adds local model bounds for portable prop and item previews.
 * Since 0.2.0-dev.33.17 (char-1a-look; version still 2, the table unchanged): the body slots KILN_VISUAL_SKIN ..
 * KILN_VISUAL_BEARD (8..12) for a character's look. Since 0.2.0-dev.33.18 (char-3-parts; version still 2, the table
 * unchanged): the remaining 13 humanoid body slots KILN_VISUAL_BODY_HEAD .. KILN_VISUAL_BODY_FEET (13..25) on the existing
 * player rig. A core without them refuses out-of-range slots (KILN_ERR_INVALID_ARGUMENT): check the capability rows
 * visuals.body (hair and beard items), visuals.body_parts (the remaining 13 body parts), visuals.body_colors (skin, eyebrow
 * and eye colours) and visuals.hair_colors (hair and beard colour gradients) before using them.
 * At 136 bytes v2 adds body_shapes (char-1b-body, since 0.2.0-dev.33.18): a client's drawn body size per entity
 * (KilnVisualsBodyShape). Check the capability rows visuals.body_scale (drawn size) and visuals.body_labels (nameplate and
 * prompt offsets).
 * At 184 bytes v2 adds parts in mods' places (since 0.2.0-dev.33.34, experimental, not yet seen in a real game):
 * placed_part_defs, placed_parts and placed_part_state. A client draws up to one model per place on a character beside the
 * game's own 24 slots. Check the capability row visuals.body_places.
 *
 * Results:
 *   KILN_OK                    request applied or queried successfully.
 *   KILN_ERR_INVALID_ARGUMENT  null pointer, invalid struct size, out-of-range slot or mode, or unknown flag bits.
 *   KILN_ERR_REVOKED           owner handle was revoked (or not active).
 *   KILN_ERR_UNAVAILABLE       kiln.visuals service has not initialized or requested slot hook is unavailable.
 *
 * Threading:
 *   set, set_batch, clear_slot, clear_entity, clear_owner, get_effective, and status synchronize internally and publish
 *   an immutable snapshot read lock-free on game/render/sim threads during ResolveEquipmentVisuals and
 *   ResolveSpawnEntityRequest.
 *
 * Append-only table: check header.size before calling members added after v1.
 */
#ifndef KILN_VISUALS_H
#define KILN_VISUALS_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_VISUALS_SERVICE "kiln.visuals"
#define KILN_VISUALS_VERSION 2u /* v2 appends set_ex, set_batch_ex, get_effective_ex */

/* Target slot for a visual override (maps to VisualEquippedItems slots + Glider spawn substitution). */
enum KilnVisualSlot {
    KILN_VISUAL_HEAD        = 0, /* VisualEquippedItems::Armour_Head (15) */
    KILN_VISUAL_UPPER_BODY  = 1, /* VisualEquippedItems::Armour_UpperBody (16) */
    KILN_VISUAL_ARMS        = 2, /* VisualEquippedItems::Armour_Arms (17) */
    KILN_VISUAL_LOWER_BODY  = 3, /* VisualEquippedItems::Armour_LowerBody (18) */
    KILN_VISUAL_FEET        = 4, /* VisualEquippedItems::Armour_Feet (19) */
    KILN_VISUAL_SHIELD      = 5, /* VisualEquippedItems::Shield (22) */
    KILN_VISUAL_MAIN_HAND   = 6, /* VisualEquippedItems::MainHand (23) */
    KILN_VISUAL_GLIDER      = 7, /* actor_spawn_entity equipment.placedEntity (EquipmentSlotType::Glider) */
    /* Since 0.2.0-dev.33.17: a character's body. Skin, eyebrows and eyes take KILN_VISUAL_KEEP with KILN_VISUAL_FLAG_COLORS
     * only (colour = color0, a keen::Color as the game's colour presets give it; color1/color2 ignored): every body slot
     * the game draws (VisualEquippedItems 0..14) gets them, as it gets the character's colour presets. Hair and beard take
     * ITEM (a hairstyle or beard item; with KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY also on a character with none), HIDE, and
     * KEEP or ITEM with KILN_VISUAL_FLAG_COLORS: then color1 is the ColorPresetId whose gradient texture the hair or beard is
     * drawn with (0: the character's own), color0 the colour asked for (informational), color2 0. Client draw only: the
     * game's bytes (CharacterSetup) stay as they are. */
    KILN_VISUAL_SKIN        = 8,  /* VisualEquippedItems 0..14: the skin colour (CharacterSetup.skinColor's) */
    KILN_VISUAL_EYEBROWS    = 9,  /* the eyebrow colour (CharacterSetup.eyeBrowColor's) */
    KILN_VISUAL_EYES        = 10, /* the eye colour (CharacterSetup.eyeColor's) */
    KILN_VISUAL_HAIR            = 11, /* VisualEquippedItems BodyPart_Hair (1) and its gradient */
    KILN_VISUAL_BEARD           = 12, /* VisualEquippedItems BodyPart_Beard (3) and its gradient */
    /* Since 0.2.0-dev.33.18 (char-3-parts): the remaining 13 humanoid body slots on the existing player rig
     * (VisualEquippedItems 0..14 minus BodyPart_Hair (1) and BodyPart_Beard (3) above). Take ITEM (with optional
     * KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY, needed for BodyPart_EyeBrow which vanilla presets leave empty) and HIDE only;
     * colours come from KILN_VISUAL_SKIN / EYEBROWS / EYES. Check capability visuals.body_parts before using them. */
    KILN_VISUAL_BODY_HEAD       = 13, /* VisualEquippedItems::BodyPart_Head (0) */
    KILN_VISUAL_BODY_EYEBROW    = 14, /* VisualEquippedItems::BodyPart_EyeBrow (2) */
    KILN_VISUAL_BODY_NECK       = 15, /* VisualEquippedItems::BodyPart_Neck (4) */
    KILN_VISUAL_BODY_COLLAR     = 16, /* VisualEquippedItems::BodyPart_Collar (5) */
    KILN_VISUAL_BODY_CHEST      = 17, /* VisualEquippedItems::BodyPart_Chest (6) */
    KILN_VISUAL_BODY_WAIST      = 18, /* VisualEquippedItems::BodyPart_Waist (7) */
    KILN_VISUAL_BODY_CROTCH     = 19, /* VisualEquippedItems::BodyPart_Crotch (8) */
    KILN_VISUAL_BODY_UPPER_ARMS = 20, /* VisualEquippedItems::BodyPart_UpperArms (9) */
    KILN_VISUAL_BODY_LOWER_ARMS = 21, /* VisualEquippedItems::BodyPart_LowerArms (10) */
    KILN_VISUAL_BODY_HANDS      = 22, /* VisualEquippedItems::BodyPart_Hands (11) */
    KILN_VISUAL_BODY_UPPER_LEGS = 23, /* VisualEquippedItems::BodyPart_UpperLegs (12) */
    KILN_VISUAL_BODY_LOWER_LEGS = 24, /* VisualEquippedItems::BodyPart_LowerLegs (13) */
    KILN_VISUAL_BODY_FEET       = 25, /* VisualEquippedItems::BodyPart_Feet (14) */
    KILN_VISUAL_SLOT_COUNT      = 26
};

enum KilnVisualMode {
    KILN_VISUAL_NONE = 0, /* Remove override for this (owner, entity, slot) */
    KILN_VISUAL_ITEM = 1, /* Render item_id in place of equipped item */
    KILN_VISUAL_HIDE = 2, /* Hide the slot's visual (armor: clear slot; shield/mainhand: hideMask bit) */
    KILN_VISUAL_KEEP = 3  /* v2: keep the worn item's look (item_id must be 0); only the dye flags and colours apply.
                             An empty slot stays empty. Not for KILN_VISUAL_GLIDER. A v1 core refuses mode 3. */
};

enum KilnVisualFlags {
    KILN_VISUAL_FLAG_NONE                = 0,
    KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY    = 1u << 0, /* Apply even if real slot has no item */
    KILN_VISUAL_FLAG_OVERRIDE_DYE        = 1u << 1, /* Use dye_item_id instead of worn item's ColorPaletteItem */
    KILN_VISUAL_FLAG_CLEAR_DYE           = 1u << 2, /* Strip worn dye (render base item colors) */
    KILN_VISUAL_FLAG_PRESERVE_ANIM_SETS  = 1u << 3, /* (MainHand/Shield) Keep real item's animation set if class differs */
    KILN_VISUAL_FLAG_LOCAL_PREVIEW       = 1u << 4, /* Client-only local preview layer (highest priority, never synced) */
    /* v2: draw the slot with the three colours of the entry's KilnVisualColors instead of its dye's colours (ITEM or KEEP
     * mode; not GLIDER). Only set_ex / set_batch_ex carry colours: set / set_batch refuse the flag. Colours show on Kiln
     * clients in the world; the game's equipment preview and UiCharacterPreview look the dye up by id and show the dye
     * (docs/re/building.md 3.2.1). A colour on a part of a model that has no tint mask changes nothing. */
    KILN_VISUAL_FLAG_COLORS              = 1u << 5,
    /* v2: the entry sits below every entry without this flag on its (entity, slot), whatever their priorities; among base
     * entries the usual priority and owner order applies. Kiln's per-item colours use it so a mod's override always wins. */
    KILN_VISUAL_FLAG_BASE_LAYER          = 1u << 6
};

typedef struct KilnVisualOverride {
    uint32_t size;        /* sizeof(KilnVisualOverride) = 32 */
    uint32_t entity_id;   /* ECS EntityId of player/character */
    uint32_t slot;        /* enum KilnVisualSlot */
    uint32_t mode;        /* enum KilnVisualMode */
    uint32_t item_id;     /* FNV-1a ItemId (when mode == KILN_VISUAL_ITEM) */
    uint32_t dye_item_id; /* Optional ColorPalette ItemId (when KILN_VISUAL_FLAG_OVERRIDE_DYE) */
    uint32_t flags;       /* enum KilnVisualFlags */
    int32_t  priority;    /* Higher wins across mods; default 0 */
} KilnVisualOverride;

/* v2: three tint colours, the dye's color0..2 (keen::ItemRenderColors). Each is a keen::Color packed 0xAABBGGRR (red in the
 * low byte), 8 bits per channel, the same values a vanilla dye stores in its itemColorCombinationSetup; Kiln converts
 * nothing. Fixed layout (no size field): arrays of it have a 16-byte stride. */
typedef struct KilnVisualColors {
    uint32_t color0;
    uint32_t color1;
    uint32_t color2;
    uint32_t reserved; /* 0 */
} KilnVisualColors;

typedef struct KilnVisualsStatus {
    uint32_t size;                     /* sizeof(KilnVisualsStatus) = 148 */
    uint32_t equipment_hook_installed; /* ResolveEquipmentVisuals hook active */
    uint32_t glider_hook_installed;    /* ResolveSpawnEntityRequest mid-hook active (server) */
    uint32_t active_entities;          /* Entities with >= 1 effective override */
    uint32_t active_entries;           /* Active raw entries across owners */
    char     detail[128];
} KilnVisualsStatus;

/* ---- since 0.2.0-dev.33.3 (api-geometry): creature attachments ---- */
/* KilnVisualsAttachment.flags */
enum KilnVisualsAttachmentFlags {
    KILN_VISUALS_ATTACH_RIGID         = 1u << 2, /* known: its RenderModel has no skeleton (kiln.internal.model_ref) */
    KILN_VISUALS_ATTACH_PLAYER_BACK   = 1u << 3, /* hide only: match the current child by player, back slot and model */
    KILN_VISUALS_ATTACH_SERVER_SLOT   = 1u << 4, /* the slot came from ServerSlotAttachment (else SlotAttachment) */
    KILN_VISUALS_ATTACH_DYNAMIC       = 1u << 5  /* independent model with a dynamic visibility input */
};

/* KilnVisualsAttachmentList.reason */
enum KilnVisualsAttachmentReason {
    KILN_VISUALS_ATTACH_OK             = 0,
    KILN_VISUALS_ATTACH_NO_WORLD       = 1, /* no server world runs in this process (a joined client, the menu) */
    KILN_VISUALS_ATTACH_INCARNATION    = 2, /* kiln.internal.world.lifetime does not cover the server world now */
    KILN_VISUALS_ATTACH_LAYOUT         = 3, /* kiln.types lacks the slot layout or catalog needed to read attachments */
    KILN_VISUALS_ATTACH_SERVICES       = 4, /* kiln.spawn, kiln.world or kiln.internal.model_ref is missing */
    KILN_VISUALS_ATTACH_NOT_FOUND      = 5, /* the creature is not loaded */
    KILN_VISUALS_ATTACH_NOT_A_CREATURE = 6, /* a player, prop or other entity: only creature and NPC templates list */
    KILN_VISUALS_ATTACH_MODEL          = 8  /* a child's model could not be told now (kiln.internal.model_ref not ready) */
};

/* One visual attachment: a direct child of a creature (its engine record's parent) with a template whose
 * ModelResource names a model, a slot from ServerSlotAttachment or SlotAttachment, and neither CombatFlags nor
 * DamageSusceptibility (hit zones and weak spots). The original rigid list excludes skinned models. The dynamic
 * list can include a child's own animated model. Neither can address part of the creature's mesh. Fixed layout. */
typedef struct KilnVisualsAttachment {
    uint32_t size;               /* sizeof(KilnVisualsAttachment) = 232 */
    uint32_t child;              /* the child's EntityId in the server world */
    uint32_t incarnation;        /* its kiln.internal.world.lifetime incarnation (nonzero) */
    uint32_t parent;             /* the creature */
    uint32_t parent_incarnation; /* the creature's incarnation (nonzero) */
    uint32_t slot;               /* keen::AttachmentSlot value */
    uint32_t flags;              /* KILN_VISUALS_ATTACH_* flags */
    uint32_t reserved;           /* 0 */
    uint64_t session;            /* kiln.world game_world_session(KILN_WORLD_SERVER) when listed */
    uint8_t  template_guid[16];  /* the child's template (game byte order) */
    uint8_t  model_guid[16];     /* the keen::RenderModel its ModelResource names */
    char     point[32];          /* the slot's keen::AttachmentSlot name ("HandR"), NUL-terminated */
    char     template_name[128]; /* the child's template name, NUL-terminated ("" when kiln.spawn has none) */
} KilnVisualsAttachment;

typedef struct KilnVisualsAttachmentList {
    uint32_t size;     /* sizeof(KilnVisualsAttachmentList) = 24 */
    uint32_t ok;       /* 1: a valid list (total may be 0); 0: no list, see reason */
    uint32_t reason;   /* KILN_VISUALS_ATTACH_* when ok == 0 */
    uint32_t total;    /* matching attachments found; only min(total, capacity) rows were written */
    uint32_t skipped;  /* slotted children excluded by the attachment filters */
    uint32_t reserved; /* 0 */
} KilnVisualsAttachmentList;

/* A short-lived client display request. The originating server identity is in attachment. */
typedef struct KilnVisualsAttachmentHide {
    KilnVisualsAttachment attachment;
    uint32_t remaining_ms; /* positive, measured from receipt on the client */
    uint32_t reserved;     /* zero */
} KilnVisualsAttachmentHide;

/* A copy of the authored box in metres, relative to the model pivot (+Y up). */
typedef struct KilnVisualsModelBox {
    float local_min[3];
    float local_max[3];
} KilnVisualsModelBox;

/* One entity's drawn body size on this client (char-1b-body). Factors multiply the size the game gives the entity:
 * height scales the model, its held items and worn equipment on all axes. Width is stored only. The label factor scales the
 * nameplate, health bar and interaction prompt offsets. 1 is the game's own size. Each factor must be finite and > 0.
 * Client draw only: the entity's game transform, colliders, step height and camera stay as they are. */
typedef struct KilnVisualsBodyShape {
    uint32_t entity_id; /* the entity id as kiln:visuals3 rows name it (low 32 bits of the server EntityId) */
    float    height;    /* drawn size factor, all three axes (the game draws a model at one scale) */
    float    width;     /* X and Z factor: kept, not drawn yet (bug-body-scale-3319) */
    float    labels;    /* nameplate / health bar / prompt offset factor */
} KilnVisualsBodyShape;

/* body_shapes flags */
#define KILN_VISUALS_BODY_REPLACE 1u /* drop every row this owner set before applying these */

/* ---- creature models (0.2.0-dev.33.28): the model a living creature is drawn with ---- */
#define KILN_VISUALS_CREATURE_MODELS_REPLACE 0x1u /* the owner's rows become exactly these */
#define KILN_VISUALS_CREATURE_MODELS_DROP 0x2u    /* the bodies are gone (a world change): nothing to take off them */
#define KILN_VISUALS_CREATURE_MODELS_FIXED 0x4u   /* since 1.0.0: the rows are placed props, a table of their own (8192) */

/* creature_models: one creature of one owner. model_guid all zero takes the owner's row away. The row counts only while
 * the entity has template_guid. GUIDs are in the game's byte order. */
typedef struct KilnVisualsCreatureModel {
    uint32_t entity_id;
    uint8_t template_guid[16];
    uint8_t model_guid[16];
} KilnVisualsCreatureModel;

enum {
    KILN_VISUALS_MODEL_OWN = 0,     /* drawn (or to be drawn) with its own model */
    KILN_VISUALS_MODEL_LOADING = 1, /* a row whose model isn't on the screen yet */
    KILN_VISUALS_MODEL_CHOSEN = 2,  /* the row's model is loaded and drawn */
    KILN_VISUALS_MODEL_REFUSED = 3, /* keeps its own model: see reason */
};
enum {
    KILN_VISUALS_MODEL_REASON_NONE = 0,
    KILN_VISUALS_MODEL_REASON_UNKNOWN_MODEL = 1, /* no such model in this game */
    KILN_VISUALS_MODEL_REASON_SKELETON = 2,      /* another skeleton than the creature's own model */
    KILN_VISUALS_MODEL_REASON_NOT_LOADED = 3,    /* not loaded after 10 seconds */
    KILN_VISUALS_MODEL_REASON_LOAD_FAILED = 4,   /* the game could not load it */
    KILN_VISUALS_MODEL_REASON_NOT_SWAPPED = 5,   /* the game kept the old body */
    KILN_VISUALS_MODEL_REASON_NO_OWN_MODEL = 6,  /* this game can't name the creature's own model */
};

typedef struct KilnVisualsCreatureModelState {
    uint32_t size;     /* in: sizeof(KilnVisualsCreatureModelState) */
    uint32_t state;    /* KILN_VISUALS_MODEL_* */
    uint32_t reason;   /* KILN_VISUALS_MODEL_REASON_* */
    uint32_t revision; /* 0 while no body of a creature with a row was seen here */
    uint8_t own_model[16];
    uint8_t drawn_model[16]; /* what this game last drew; own_model while revision is 0 */
} KilnVisualsCreatureModelState;

/* Parts in mods' places (since 0.2.0-dev.33.34). A *place* is a number of a mod's (the FNV-1a 32 of "mod:place"); one
 * character draws at most one part in one place, beside what the game's 24 slots draw. A *def* says what the part of one
 * item looks like; a character's *list* says which parts it has. Masks are RenderEquipment's: slot bits are
 * keen::VisualEquippedItems (the BodyPart values), fits are keen::BlendShapeFlags. */
enum {
    KILN_VISUALS_PLACED_NOT_IN_FIRST_PERSON = 1u, /* the own character's part is not drawn in first person */
    KILN_VISUALS_PLACED_HAIR_GRADIENT = 2u,       /* shaded with the character's hair colour */
    KILN_VISUALS_PLACED_BEARD_GRADIENT = 4u,      /* shaded with the character's beard colour */
};
enum { /* KilnVisualsPlacedPartState.state */
    KILN_VISUALS_PLACED_DRAWN = 0,
    KILN_VISUALS_PLACED_HIDDEN = 1,      /* there, and not drawn now (gear over it, first person, ...) */
    KILN_VISUALS_PLACED_NOT_LOADED = 2,  /* no def yet, the model is still loading or did not load, or not met yet */
    KILN_VISUALS_PLACED_NO_POSE = 3,     /* the pose its bones follow is not there (yet) */
    KILN_VISUALS_PLACED_SCENE_FULL = 4,  /* the renderer made no instance; tried again */
    KILN_VISUALS_PLACED_UNAVAILABLE = 5, /* no model fits this character, or the item names none */
};

/* One model of a def: for characters that have all of `fits`; of several, the one with the most fits, then the one with
 * Female, then the lowest number. model all zero: the model the item itself names for the character. bone_set 0: bound to
 * the player's own pose; else the FNV-1a 32 of the mod's bone set "mod:set", and bound to that set's pose. */
typedef struct KilnVisualsPlacedModel {
    uint32_t fits;
    uint8_t model[16];
    uint32_t bone_set;
} KilnVisualsPlacedModel;

typedef struct KilnVisualsPlacedPartDef {
    uint32_t item_id;
    uint32_t place_id;
    uint32_t hidden_with; /* slots: not drawn while the equipment or another part hides one of them */
    uint32_t hidden_by;   /* slots: not drawn while one of them draws something */
    uint32_t hidden_for;  /* fits: not drawn while the character has one of them */
    uint32_t flags;       /* KILN_VISUALS_PLACED_* */
    uint32_t hides;       /* slots this part hides while it is there: not while its model is missing or it is covered */
    uint32_t adds_fits;   /* fits this part raises */
    const KilnVisualsPlacedModel* models;
    uint32_t model_count;  /* at most 256 */
    uint32_t region_count; /* at most 255 */
    const uint8_t* regions; /* region_count x 16 bytes, one shape GUID each */
} KilnVisualsPlacedPartDef;

/* One part of one character. flags bit i: colour i is color<i> here (the game's 0xAABBGGRR), else the character's own
 * skin, eyebrow or eye colour. */
typedef struct KilnVisualsPlacedPart {
    uint32_t place_id;
    uint32_t item_id;
    uint32_t flags;
    uint32_t color0;
    uint32_t color1;
    uint32_t color2;
} KilnVisualsPlacedPart;

/* Since 1.0. An optional suffix selected by base.flags bit 3 and row_size. A separate model at
 * a joint of the player's pose. It never shares the player's skin palette. */
#define KILN_VISUALS_PLACED_RIGID 8u
typedef struct KilnVisualsRigidPart {
    KilnVisualsPlacedPart base;
    uint8_t model[16];
    uint32_t joint; /* player skeleton, 0..101 */
    float offset[3]; /* joint space, metres */
    float rotation[4]; /* unit quaternion, xyzw */
    float scale;
} KilnVisualsRigidPart;

typedef struct KilnVisualsPlacedPartState {
    uint32_t place_id;
    uint32_t item_id;
    uint32_t state; /* KILN_VISUALS_PLACED_* states */
    uint32_t bone_set;
    uint8_t model[16]; /* the model asked for, all zero while none is */
} KilnVisualsPlacedPartState;

typedef struct KilnVisualsApi {
    KilnServiceHeader header; /* { sizeof(KilnVisualsApi), KILN_VISUALS_VERSION } */
    KilnResult (KILN_CALL* set)(KilnOwner owner, const KilnVisualOverride* entry);
    KilnResult (KILN_CALL* set_batch)(KilnOwner owner, const KilnVisualOverride* entries, uint32_t count);
    KilnResult (KILN_CALL* clear_slot)(KilnOwner owner, uint32_t entity_id, uint32_t slot, uint32_t flags);
    KilnResult (KILN_CALL* clear_entity)(KilnOwner owner, uint32_t entity_id, uint32_t flags);
    KilnResult (KILN_CALL* clear_owner)(KilnOwner owner);
    KilnResult (KILN_CALL* get_effective)(uint32_t entity_id, uint32_t slot, KilnVisualOverride* out);
    KilnResult (KILN_CALL* status)(KilnVisualsStatus* out);

    /* ---- v2, since 0.2.0-dev.32.35 (check header.size >= offsetof(KilnVisualsApi, get_effective_ex) + sizeof(void*)) ----
     * set_ex: set with colours. colors is read when entry->flags has KILN_VISUAL_FLAG_COLORS (then it must not be NULL and
     *   its reserved must be 0); it may be NULL otherwise. Same results as set.
     * set_batch_ex: set_batch with colours: colors is NULL or an array of count KilnVisualColors parallel to entries (entry
     *   i's colours are colors[i]); NULL refuses any entry with KILN_VISUAL_FLAG_COLORS. All or nothing, as set_batch.
     * get_effective_ex: get_effective plus the winner's colours in *out_colors (all 0 when it has no
     *   KILN_VISUAL_FLAG_COLORS; out_colors may be NULL). */
    KilnResult (KILN_CALL* set_ex)(KilnOwner owner, const KilnVisualOverride* entry, const KilnVisualColors* colors);
    KilnResult (KILN_CALL* set_batch_ex)(KilnOwner owner, const KilnVisualOverride* entries, const KilnVisualColors* colors,
                                         uint32_t count);
    KilnResult (KILN_CALL* get_effective_ex)(uint32_t entity_id, uint32_t slot, KilnVisualOverride* out,
                                             KilnVisualColors* out_colors);

    /* ---- since 0.2.0-dev.33.3 (api-geometry; check header.size >= offsetof(KilnVisualsApi, creature_attachments) +
     * sizeof(void*)): a creature's rigid attachment children, see KilnVisualsAttachment ----
     * creature_attachments: the server world's direct children of `creature` that are rigid visual attachments, ascending
     *   child id. Tick thread (KILN_ERR_WRONG_THREAD otherwise). KILN_ERR_INVALID_ARGUMENT: a bad size, result NULL, or
     *   out NULL with capacity > 0. Otherwise KILN_OK and *result says whether the list is valid (ok 1, possibly empty)
     *   or why there is none (ok 0, reason KILN_VISUALS_ATTACH_*); the first min(total, capacity) rows are written. */
    KilnResult (KILN_CALL* creature_attachments)(KilnEntity creature, KilnVisualsAttachment* out, uint32_t capacity,
                                                 KilnVisualsAttachmentList* result);
    /* Appended at 96. Same list contract as creature_attachments, for independently drawn models with a dynamic
     * visibility input. A dedicated server reads the template model identity without requiring renderer data. */
    KilnResult (KILN_CALL* creature_drawables)(KilnEntity creature, KilnVisualsAttachment* out, uint32_t capacity,
                                              KilnVisualsAttachmentList* result);
    /* Server tick. KILN_OK only while both incarnations, session, template, slot and parent still match.
     * KILN_ERR_NOT_FOUND if no longer current, KILN_ERR_UNAVAILABLE without the required readers. */
    KilnResult (KILN_CALL* attachment_current)(const KilnVisualsAttachment* attachment);
    /* Client presentation only. Replaces this owner's whole set in the specified KilnClientState.client_session.
     * Count zero clears the owner, even during shutdown. Also cleared by clear_owner or owner retirement.
     * No component, combat, item or save writes. KILN_ERR_NOT_FOUND without the expected active client world. */
    KilnResult (KILN_CALL* hide_attachments)(KilnOwner owner, uint32_t client_session,
                                            const KilnVisualsAttachmentHide* rows, uint32_t count);
    /* Tick thread. Query one exact template name (item_id = 0) or item icon (empty name).
     * Since 0.2.0-dev.33.7. No entity required. Excludes child models and collision shapes.
     * KILN_ERR_NOT_FOUND for missing or empty models, KILN_ERR_UNAVAILABLE without resident
     * render data (including dedicated servers). Only KILN_OK yields a usable box. */
    KilnResult (KILN_CALL* model_bounds)(uint32_t item_id, KilnStr template_name, KilnVisualsModelBox* out);
    /* Appended at 128 (char-1b-body; check header.size >= 136). Client presentation only: sets this owner's drawn body
     * sizes. A row whose factors are all 1 removes that entity's row. KILN_VISUALS_BODY_REPLACE first drops every row
     * the owner set (count 0 with it clears the owner). Rows are also dropped by clear_owner and owner retirement; a new
     * client world session keeps them (entity ids are reused across worlds, so an owner clears or replaces its rows when
     * the world changes). Any thread. KILN_ERR_INVALID_ARGUMENT: rows NULL with count > 0, row_size smaller than
     * sizeof(KilnVisualsBodyShape), entity 0, a factor that is not finite and > 0, unknown flag bits, or more shaped
     * entities than the table holds (1024, all owners together). KILN_ERR_UNAVAILABLE before the service has started.
     * All or nothing. */
    KilnResult (KILN_CALL* body_shapes)(KilnOwner owner, const KilnVisualsBodyShape* rows, uint32_t count,
                                        uint32_t row_size, uint32_t flags);
    /* Appended at 136 (0.2.0-dev.33.28; check header.size >= 160). Sets which creatures are drawn with another model, per
     * owner; of several owners the newest row wins. Server: the list only (a dedicated server draws nothing). Client: the
     * change is made inside the game's own drawing program, once the model is loaded. Tick thread (server or client).
     * A model this game doesn't have, or one with another skeleton, is kept as a REFUSED row: the call still succeeds.
     * KILN_ERR_INVALID_ARGUMENT: rows NULL with count > 0, row_size smaller than a row, entity 0, a zero template with a
     * model, unknown flags. KILN_ERR_BUFFER_TOO_SMALL: more than 4096 changed creatures
     * (FIXED: 8192 placed props). KILN_ERR_UNAVAILABLE: the
     * feature is off here (row visuals.creature_model). KILN_ERR_WRONG_THREAD. All or nothing.
     * FIXED (1.0.0, row visuals.prop_model; older versions answer KILN_ERR_INVALID_ARGUMENT): the rows are placed props.
     * REPLACE and DROP then touch those rows only. Any model fits a prop the game doesn't pose; the skeleton is checked
     * at the change, so a posed prop can go from LOADING to REFUSED. */
    KilnResult (KILN_CALL* creature_models)(KilnOwner owner, const KilnVisualsCreatureModel* rows, uint32_t count,
                                            uint32_t row_size, uint32_t flags);
    /* Appended at 144. What one creature is drawn with, also one nobody changed (then OWN and its template's model).
     * Tick thread. KILN_ERR_NOT_FOUND: no such creature here. KILN_ERR_UNAVAILABLE: the game data isn't ready. */
    KilnResult (KILN_CALL* creature_model_state)(uint32_t entity_id, KilnVisualsCreatureModelState* out);
    /* Appended at 152. The model an item (item_id != 0) or a template (by name) is drawn with. Tick thread.
     * KILN_ERR_NOT_FOUND: no such item or template, or it names no model. */
    KilnResult (KILN_CALL* model_guid)(uint32_t item_id, KilnStr template_name, uint8_t out_guid[16]);
    /* Appended at 160 (since 0.2.0-dev.33.34, experimental). Replaces the owner's defs; count 0 takes them away. Rows are
     * row_size apart (>= sizeof). The newest set of any owner with a def for an item counts. A dedicated server accepts
     * and draws nothing. Any thread. */
    KilnResult (KILN_CALL* placed_part_defs)(KilnOwner owner, const KilnVisualsPlacedPartDef* defs, uint32_t count,
                                             uint32_t row_size);
    /* The whole list of one character for this owner (entity_id as this game numbers it); 0 parts and 0 regions take the
     * owner's row away. The newest list of any owner counts. Kiln keeps it until it is replaced, the owner goes, or the
     * service does: the caller clears its lists when the world changes. A dedicated server accepts and draws nothing. */
    KilnResult (KILN_CALL* placed_parts)(KilnOwner owner, uint32_t entity_id, const KilnVisualsPlacedPart* parts,
                                         uint32_t count, uint32_t row_size, const uint8_t* regions,
                                         uint32_t region_count);
    /* What the last drawn step found for each part of one character. *count: how many there are; fewer places in `out`
     * than that: KILN_ERR_BUFFER_TOO_SMALL and nothing copied. Any thread. */
    KilnResult (KILN_CALL* placed_part_state)(uint32_t entity_id, KilnVisualsPlacedPartState* out, uint32_t capacity,
                                              uint32_t* count);
} KilnVisualsApi;

/* Since 1.0. Replace this owner's wing turns in the current client world. No rows releases the owner. */
typedef struct KilnVisualsWing {
    uint32_t player;
    uint8_t template_guid[16];
    float rotation[4];
} KilnVisualsWing;

typedef struct KilnVisualsWingsApi {
    KilnVisualsApi base;
    KilnResult (KILN_CALL* wings)(KilnOwner owner, const KilnVisualsWing* rows, uint32_t count);
} KilnVisualsWingsApi;

/* Since 1.0. The figure in the game's own character preview, and what of a mod's body it wears (capability row
 * visuals.preview_parts). */
enum {
    KILN_VISUALS_FIGURE_NONE = 0,   /* the game's own figure everywhere */
    KILN_VISUALS_FIGURE_EDITOR = 1, /* the character creator's or the barber's */
    KILN_VISUALS_FIGURE_OWN = 2     /* the player's own character on the inventory pages */
};
enum {
    /* the rows are all it wears; without it the rows are ignored and it wears what `entity` wears in the world */
    KILN_VISUALS_FIGURE_ROWS = 1
};
#define KILN_VISUALS_FIGURE_BARBER 0xffffffffu /* save_slot of the barber */

typedef struct KilnVisualsFigurePart {
    uint32_t slot;    /* KILN_VISUAL_HAIR, KILN_VISUAL_BEARD or KILN_VISUAL_BODY_* */
    uint32_t item_id; /* 0: nothing is drawn there */
} KilnVisualsFigurePart;

typedef struct KilnVisualsFigure {
    uint32_t size; /* sizeof(KilnVisualsFigure) */
    uint32_t kind; /* KILN_VISUALS_FIGURE_* */
    uint32_t flags;
    uint32_t entity;    /* the player's character in the client world; 0: none (the creator) */
    uint32_t list;      /* whose placed_parts it wears: a character's, or an id of the caller's own; 0: none */
    uint32_t save_slot; /* EDITOR: the save slot the creator fills, or KILN_VISUALS_FIGURE_BARBER */
    uint32_t opening;   /* EDITOR: another number each time an editor opens */
    uint32_t count;     /* rows in parts */
    const KilnVisualsFigurePart* parts;
} KilnVisualsFigure;

typedef struct KilnVisualsFigureApi {
    KilnVisualsWingsApi base;
    /* Replaces what the figure wears (NULL or KIND_NONE: nothing). Any thread. *left (may be NULL): 1 while something of
     * Kiln's is still on a figure the game has not updated since; call again to have the last links taken out.
     * KILN_ERR_INVALID_ARGUMENT, KILN_ERR_REVOKED, or KILN_ERR_UNAVAILABLE where the row is off. */
    KilnResult (KILN_CALL* figure)(KilnOwner owner, const KilnVisualsFigure* figure, uint32_t* left);
} KilnVisualsFigureApi;

#ifdef __cplusplus
static_assert(sizeof(KilnVisualOverride) == 32, "KilnVisualOverride ABI v1 size mismatch");
static_assert(sizeof(KilnVisualsStatus) == 148, "KilnVisualsStatus ABI v1 size mismatch");
static_assert(sizeof(KilnVisualColors) == 16, "KilnVisualColors ABI v2 size mismatch");
static_assert(offsetof(KilnVisualsApi, status) == 56, "KilnVisualsApi v1 tail (status) moved");
static_assert(offsetof(KilnVisualsApi, set_ex) == 64, "KilnVisualsApi v2 set_ex after the v1 table");
static_assert(offsetof(KilnVisualsApi, creature_attachments) == 88, "KilnVisualsApi 0.2.0-dev.33.3 tail after the v2 table");
static_assert(offsetof(KilnVisualsApi, creature_drawables) == 96 && offsetof(KilnVisualsApi, attachment_current) == 104 &&
              offsetof(KilnVisualsApi, hide_attachments) == 112 && offsetof(KilnVisualsApi, model_bounds) == 120 &&
              offsetof(KilnVisualsApi, body_shapes) == 128 && offsetof(KilnVisualsApi, creature_models) == 136 &&
              offsetof(KilnVisualsApi, creature_model_state) == 144 && offsetof(KilnVisualsApi, model_guid) == 152 &&
              offsetof(KilnVisualsApi, placed_part_defs) == 160 && offsetof(KilnVisualsApi, placed_parts) == 168 &&
              offsetof(KilnVisualsApi, placed_part_state) == 176 && sizeof(KilnVisualsApi) == 184,
              "KilnVisualsApi size mismatch");
static_assert(sizeof(KilnVisualsPlacedModel) == 24 && offsetof(KilnVisualsPlacedModel, bone_set) == 20,
              "placed model layout");
static_assert(sizeof(KilnVisualsPlacedPartDef) == 56 && offsetof(KilnVisualsPlacedPartDef, models) == 32 &&
                  offsetof(KilnVisualsPlacedPartDef, regions) == 48,
              "placed part def layout (x64)");
static_assert(sizeof(KilnVisualsPlacedPart) == 24 && sizeof(KilnVisualsPlacedPartState) == 32, "placed part layouts");
static_assert(sizeof(KilnVisualsRigidPart) == 76 && sizeof(KilnVisualsWing) == 36, "player model layouts");
static_assert(sizeof(KilnVisualsFigure) == 40 && offsetof(KilnVisualsFigure, parts) == 32 && sizeof(KilnVisualsFigurePart) == 8 &&
              offsetof(KilnVisualsFigureApi, figure) == sizeof(KilnVisualsWingsApi), "preview figure layouts");
static_assert(sizeof(KilnVisualsRigidPart) == 76 && offsetof(KilnVisualsRigidPart, rotation) == 56, "rigid part layout");
static_assert(sizeof(KilnVisualsCreatureModel) == 36 && offsetof(KilnVisualsCreatureModel, model_guid) == 20,
              "creature model row layout");
static_assert(sizeof(KilnVisualsCreatureModelState) == 48 && offsetof(KilnVisualsCreatureModelState, drawn_model) == 32,
              "creature model state layout");
static_assert(sizeof(KilnVisualsBodyShape) == 16 && offsetof(KilnVisualsBodyShape, labels) == 12, "body shape layout");
static_assert(sizeof(KilnVisualsModelBox) == 24 && offsetof(KilnVisualsModelBox, local_max) == 12, "model box layout");
static_assert(sizeof(KilnVisualsAttachmentHide) == 240, "KilnVisualsAttachmentHide layout");
static_assert(sizeof(KilnVisualsAttachment) == 232 && offsetof(KilnVisualsAttachment, session) == 32 &&
                  offsetof(KilnVisualsAttachment, point) == 72 && offsetof(KilnVisualsAttachment, template_name) == 104,
              "KilnVisualsAttachment layout (x64)");
static_assert(sizeof(KilnVisualsAttachmentList) == 24, "KilnVisualsAttachmentList layout");
}
#endif
#endif /* KILN_VISUALS_H */
