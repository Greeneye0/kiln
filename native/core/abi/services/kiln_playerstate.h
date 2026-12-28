/* SPDX-License-Identifier: MIT
 * kiln.playerstate v1: what a player is doing right now, read from the game's own components.
 *
 * Every state is a value of a "source": a field of a component plus the game enum that names its bits or values. The
 * field offset and the names come from the game's reflection on the running build, so a state the game adds appears
 * here with its own name and a state it renumbers keeps working. Usage: docs/kiln/services/player-state.md.
 *
 * Threads: call on the thread that steps the world you want, with no sim step running.
 *  - The server world's thread (Pre/Post): the authoritative state of every player, also on a host.
 *  - A joined client's main thread: the local player from the prediction world, others from replicated components.
 *  Anything else answers KILN_ERR_WRONG_THREAD. */
#ifndef KILN_PLAYERSTATE_H
#define KILN_PLAYERSTATE_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_PLAYERSTATE_SERVICE "kiln.playerstate"
#define KILN_PLAYERSTATE_VERSION 1u
#define KILN_PLAYERSTATE_SOURCES 24u  /* source ids are 1..23 */
#define KILN_PLAYERSTATE_SLOTS 24u
#define KILN_PLAYERSTATE_CLIENT_ACTIONS 48u
#define KILN_PLAYERSTATE_KNOWN_CLIENT_ACTIONS 23u /* KilnPlayerSnapshot.known bit: client_versions was read */
#define KILN_PLAYERSTATE_KNOWN_SEEKS_GROUND 24u   /* KilnPlayerSnapshot.known bit: see KILN_PLAYERSTATE_WANT_GROUND (since mod API 0.2.80) */

/* scan() want mask: what to read. Each component read is a cost, so ask for what you need. */
enum {
    KILN_PLAYERSTATE_WANT_ACTOR = 1u << 0,  /* Actor: flags, abilities, the running action, collider mode */
    KILN_PLAYERSTATE_WANT_EXTRA = 1u << 1,  /* Climb, HookShot, ranged weapon, fishing, cooking, revive, environment, buff counts */
    KILN_PLAYERSTATE_WANT_VITALS = 1u << 2, /* NetworkPlayerAttributes */
    KILN_PLAYERSTATE_WANT_BASE_ZONE = 1u << 3, /* in_base (kiln.build's base list, the player's position) */
    KILN_PLAYERSTATE_WANT_MOTION = 1u << 4, /* DynamicLocomotion, PlayerState */
    KILN_PLAYERSTATE_WANT_INPUT = 1u << 5,  /* PlayerInput (held inputs, client UI flags, client action versions), ActorInput */
    KILN_PLAYERSTATE_WANT_GROUND = 1u << 6, /* since mod API 0.2.80: sets known's bit KNOWN_SEEKS_GROUND on a body the game looks for ground
                                               under, so that a missing Grounded flag means something. Not on a villager (the
                                               game raises no Grounded on one who stands) nor, on a server, on a body without a
                                               MovementCollider. An older service leaves the bit clear */
};

/* KilnPlayerSnapshot.world */
enum {
    KILN_PLAYERSTATE_SERVER = 0,     /* the server world: authoritative */
    KILN_PLAYERSTATE_PREDICTION = 1, /* a joined client's prediction of its own player */
    KILN_PLAYERSTATE_REPLICATED = 2, /* a joined client's replicated copy (NetworkActor) */
};

typedef struct KilnPlayerAction {
    uint32_t sequence;     /* FNV-1a of the sequence GUID; 0 = none */
    uint16_t trigger;      /* keen::actor::ActionSequenceTrigger */
    uint8_t input;         /* keen::ecs::PlayerInputType that triggered it */
    uint8_t call_index;
    int64_t trigger_time;  /* ECS time, ns: identifies this start together with sequence */
    int64_t played_ns;     /* how far it has played */
    int64_t length_ns;
    uint64_t used_slot;    /* InventorySlotId: u32 inventory entity, then u8 index */
    uint32_t used_item, used_pide, ammo_item, cost_item;
    uint32_t sub_index;
    uint32_t host;         /* interaction host entity, 0 = none */
} KilnPlayerAction;

typedef struct KilnPlayerSnapshot {
    uint32_t size;
    KilnEntity entity;
    uint32_t world;        /* KILN_PLAYERSTATE_* */
    uint32_t known;        /* bit n set: values[n] was read */
    uint64_t values[KILN_PLAYERSTATE_SOURCES];
    KilnPlayerAction action;
    uint8_t has_action, has_vitals, has_jump, in_base; /* in_base: 0 no, 1 yes, 2 unknown */
    uint16_t health, health_max, stamina, stamina_max, mana, mana_max, body_heat, body_heat_max, special, special_max,
        fog, fog_max, oxygen, oxygen_max, level, comfort;
    uint8_t jump_count, can_swim, can_dive, has_buffs;
    uint8_t food_buffs, buffs, debuffs, rested_buff, terrain_debuff, hungry, reserved[2]; /* food_buffs: real food, not the hunger marker */
    int64_t last_jump_time, server_time, glider_time; /* server_time: the world's ECS time, ns */
    float water_depth, reserved2;
    uint32_t client_versions[KILN_PLAYERSTATE_CLIENT_ACTIONS]; /* version of each versioned client action: see client_action_info */
} KilnPlayerSnapshot;

typedef struct KilnPlayerSourceInfo {
    uint32_t size;
    uint32_t id;
    uint32_t kind;       /* 0 enum (one value at a time), 1 bitmask */
    uint32_t count;      /* entries in the game's enum */
    uint32_t tier;       /* KILN_PLAYERSTATE_WANT_* that reads it */
    uint32_t resolved;   /* 1: the field and the enum were found on this build */
    char component[64];
    char field[64];
    char enum_type[64];
} KilnPlayerSourceInfo;

typedef struct KilnPlayerItemInfo {
    uint32_t size;
    uint32_t id;
    uint32_t category;     /* keen::ItemCategory */
    uint32_t ammunition;   /* keen::AmmunitionType */
    uint32_t slot;         /* keen::EquipmentSlotType */
    uint32_t buff;         /* id of equipment.appliedBuff; 0 none */
    uint32_t buff_slot;    /* keen::BuffSlotType of that buff; 0xFFFFFFFF unknown */
    uint32_t name_len;
    char name[128];
    char category_name[32], slot_name[32], ammunition_name[32], buff_slot_name[32]; /* the game's enum names */
} KilnPlayerItemInfo;

typedef struct KilnPlayerEquipment {
    uint32_t size;
    uint32_t count;        /* entries of slots / items below */
    uint64_t slots[KILN_PLAYERSTATE_SLOTS];
    uint32_t items[KILN_PLAYERSTATE_SLOTS];
    uint32_t stack[KILN_PLAYERSTATE_SLOTS];
    uint64_t held_slot;    /* in hand: what the running action uses, else the selected action bar slot */
    uint32_t held_item;
    int32_t hotbar;        /* selected action bar index 0..15; -1 unknown */
} KilnPlayerEquipment;

typedef struct KilnPlayerBuff {
    uint32_t id;        /* BuffTypeId */
    uint32_t entity;    /* the buff's entity */
    uint32_t slot;      /* keen::BuffSlotType */
    uint32_t cleansed;
    int64_t life_ns, end_ns; /* BuffNetworkData of the buff entity; end 0 = unknown */
    uint32_t level;
    uint32_t index;     /* since 0.2.0-dev.31.13: its place in its slot group (food 0..3, buff 0..15 in the game's
                           window and 16..127 in Kiln's bank since 0.2.0-dev.33.38, debuff 0..15, rested and terrain 0);
                           current location only, not identity across steps; an older kiln-players.dll leaves it 0 */
} KilnPlayerBuff;

/* Where a player's camera is and where it looks (aim, since 0.2.0-dev.27): PlayerInput.fromClient.camera, the camera
 * the player's client sends with its input every step (keen::ecs::ClientCamera). The game's camera is third person: the
 * view ray starts at the camera, behind the character, not at its eyes. The camera's forward is its orientation applied
 * to (0, 0, 1), as the game's own code turns it (kiln.rules' steered glider uses the same). */
typedef struct KilnPlayerAim {
    uint32_t size;         /* set to sizeof(KilnPlayerAim) before calling */
    uint32_t world;        /* KILN_PLAYERSTATE_SERVER, or KILN_PLAYERSTATE_PREDICTION for a joined client's own player */
    int64_t position[3];   /* keen::WorldPosition: x, y, z in 32.32 fixed point metres */
    float orientation[4];  /* keen::Quaternion x, y, z, w */
    float distance;        /* camera distance (the third-person boom) */
    float fov_y;           /* vertical field of view, radians */
    int64_t server_time;   /* the world's ECS time, ns, when read */
} KilnPlayerAim;

/* Since dev.33: a connection in a server world. Keep this token instead of the reusable entity id. */
typedef struct KilnPlayerInputSession {
    uint64_t world_session; /* opaque identifier, advances on server world replacement */
    uint64_t joined_step;   /* when the player roster observed this join */
    KilnEntity entity;
    uint32_t connection;   /* exact player record handle */
    uint32_t peer;         /* machine handle, even when the player record handle is reused */
    uint32_t reserved;
} KilnPlayerInputSession;

enum {
    KILN_PLAYER_INPUT_MOVE = 0x01u,
    KILN_PLAYER_INPUT_LOOK = 0x02u,
    KILN_PLAYER_INPUT_JUMP = 0x04u,
    KILN_PLAYER_INPUT_SPRINT = 0x08u,
    KILN_PLAYER_INPUT_SNEAK = 0x10u,
    /* since 0.2.0-dev.33.37: the right mouse button (the input of the game's Block binding) with keyboard and mouse, or the pad's aim
     * trigger (RangedCombatArm), by the device of the player's sample, whatever is in hand */
    KILN_PLAYER_INPUT_SECONDARY_BUTTON = 0x20u,
};
enum {
    KILN_PLAYER_INPUT_UNAVAILABLE = 0u,
    KILN_PLAYER_INPUT_STALE = 1u,
    KILN_PLAYER_INPUT_FRESH = 2u,
};
enum {
    KILN_PLAYER_INPUT_NONE = 0u,
    KILN_PLAYER_INPUT_REPLICATED = 1u,
    KILN_PLAYER_INPUT_SYNTHETIC = 2u,
};

typedef struct KilnPlayerInputSample {
    uint32_t size;         /* set by the caller */
    uint32_t status, source, fields;
    uint64_t sample_step, read_step;
    float move[2];         /* local right and forward, in the unit disk */
    float look[3];         /* camera forward in world space, unit length */
    uint32_t held, pressed, released; /* jump/sprint/sneak/second-button bits use the same values as fields */
} KilnPlayerInputSample;

/* Since dev.33: per-slot gear visibility (Helmet, UpperBody, LowerBody, Feet, Gloves).
 * Stable Kiln slot mask bits mapped at run time from keen::ecs::PlayerState.playerStateMask
 * (keen::ecs::PlayerFlags.Hide*). */
enum {
    KILN_GEAR_SLOT_NONE       = 0u,
    KILN_GEAR_SLOT_HELMET     = 1u << 0,
    KILN_GEAR_SLOT_UPPER_BODY = 1u << 1,
    KILN_GEAR_SLOT_LOWER_BODY = 1u << 2,
    KILN_GEAR_SLOT_FEET       = 1u << 3,
    KILN_GEAR_SLOT_GLOVES     = 1u << 4,
    KILN_GEAR_SLOT_ALL        = 0x1Fu,
};

/* KilnPlayerGearWriteResult.status */
enum {
    KILN_GEAR_WRITE_WRITTEN       = 0u, /* written through kiln.world's tracked path */
    KILN_GEAR_WRITE_UNCHANGED     = 1u, /* requested slots already held the requested state; nothing marked */
    KILN_GEAR_WRITE_STALE_SESSION = 2u, /* player left, slot changed hands, or server world changed */
    KILN_GEAR_WRITE_NO_COMPONENT  = 3u, /* entity no longer exists or lacks PlayerState */
    KILN_GEAR_WRITE_OUT_OF_RANGE  = 4u, /* live PlayerState does not match its reflected layout */
    KILN_GEAR_WRITE_REFUSED       = 5u, /* refused before write (guarded session/layout check or world refusal) */
    KILN_GEAR_WRITE_FAULTED       = 6u, /* guarded read or tracked write faulted; component left unchanged */
    KILN_GEAR_WRITE_DROPPED       = 7u, /* server world closed or tracked-write program unavailable */
};

/* KilnPlayerGearWriteResult.flags */
enum {
    KILN_GEAR_FLAG_BITS_KNOWN = 1u << 0, /* SAVED and REPLICATED are known on this build */
    KILN_GEAR_FLAG_SAVED      = 1u << 1, /* engine save-tracking bit is set on PlayerState */
    KILN_GEAR_FLAG_REPLICATED = 1u << 2, /* engine replication bit is set on PlayerState */
    KILN_GEAR_FLAG_CHECKED    = 1u << 3, /* selected flags were read after a later game update */
    KILN_GEAR_FLAG_KEPT       = 1u << 4, /* with CHECKED: all requested flags matched at readback */
    KILN_GEAR_FLAG_READ       = 1u << 5, /* before_hidden and after_hidden are valid */
    KILN_GEAR_FLAG_HELD       = 1u << 6, /* since 0.2.0-dev.33.4: Kiln also holds the requested slots in the server's copy of
                                            the player's own client settings (PlayerInput.fromClientSettings) from every step's
                                            input copy on, so the game's per-step copy back into PlayerState keeps the request.
                                            Clear: this build cannot hold it, and a joined client's own Hide settings win */
};

typedef struct KilnPlayerGearVisibility {
    uint32_t size;   /* set to sizeof(KilnPlayerGearVisibility) before calling */
    uint32_t world;  /* KILN_PLAYERSTATE_SERVER, _PREDICTION, or _REPLICATED */
    uint32_t known;  /* KILN_GEAR_SLOT_* mask of slots resolved and read */
    uint32_t hidden; /* KILN_GEAR_SLOT_* mask of slots currently hidden (1 = hidden, 0 = shown) */
} KilnPlayerGearVisibility;

typedef struct KilnPlayerGearWriteResult {
    uint32_t size;          /* sizeof(KilnPlayerGearWriteResult) */
    uint32_t status;        /* KILN_GEAR_WRITE_* */
    KilnEntity entity;
    uint32_t mask;          /* KILN_GEAR_SLOT_* slots requested to change */
    uint32_t requested;     /* requested hidden state for bits in mask (masked by mask) */
    uint32_t before_hidden; /* hidden mask before the write (valid when KILN_GEAR_FLAG_READ) */
    uint32_t after_hidden;  /* hidden mask after the write (valid when KILN_GEAR_FLAG_READ) */
    uint32_t flags;         /* KILN_GEAR_FLAG_* */
    uint32_t steps;         /* sim steps from request to result */
    uint32_t reserved;
    KilnStr reason;         /* empty on WRITTEN/UNCHANGED; valid during callback */
} KilnPlayerGearWriteResult;

typedef void(KILN_CALL* KilnPlayerGearWriteFn)(const KilnPlayerGearWriteResult* result, void* user);

/* A versioned action the client sends (PlayerInput.fromClient and fromAdminClient, named by the game's own field): it
 * counts a version up, and a game program runs the action once when that differs from ServerConsumedPlayerInput. */
typedef struct KilnPlayerClientAction {
    uint32_t size;
    uint32_t index;
    uint32_t bytes;       /* size of the action's struct */
    uint32_t cancelable;  /* Kiln can hold it for a listener on this build (client_action_hold): its consumed version is
                             known, the action fits KilnPlayerHeldAction, and the hold point resolved */
    char name[48];        /* "changeEquipmentAction", "adminTeleport" */
} KilnPlayerClientAction;

/* A client action Kiln holds for its listener (client_action_hold). */
typedef struct KilnPlayerHeldAction {
    uint32_t size;        /* set to sizeof(KilnPlayerHeldAction) before calling */
    KilnEntity entity;
    uint32_t index;       /* client_action_info index */
    uint32_t version;     /* the version the client sent */
    uint32_t bytes;       /* bytes of payload used */
    uint32_t reserved;
    uint8_t payload[160]; /* the action's struct as the client sent it */
} KilnPlayerHeldAction;

/* One leaf field of the game's keen::ecs::NetworkPlayerAttributes (attributes_field, since 0.2.0-dev.32.37): where it sits
 * on this build, from the game's reflection. */
typedef struct KilnPlayerAttributeField {
    uint32_t size;   /* set to sizeof(KilnPlayerAttributeField) before calling */
    uint32_t offset; /* bytes into the component */
    uint32_t width;  /* bytes */
    uint32_t kind;   /* the reflected kind after typedefs: KILN_TYPE_* of kiln_types.h (KILN_TYPE_U16, KILN_TYPE_F32, KILN_TYPE_ENUM...) */
    char name[64];   /* "health", "armorAttributes.physicalArmor" (a nested struct's fields are dotted) */
} KilnPlayerAttributeField;

typedef struct KilnPlayerStateStatus {
    uint32_t size;
    uint8_t reflection;  /* field offsets and enum names came from the game */
    uint8_t cancel;      /* actions can be stopped on this build */
    uint8_t names;       /* sequence names can be read */
    uint8_t items;       /* item details can be read */
    uint32_t sources;    /* sources resolved */
    uint8_t client_hold; /* client actions can be held, and so canceled, on this build (client_action_hold) */
    uint8_t aim;         /* since 0.2.0-dev.27: aim() reads the camera on this build (PlayerInput.fromClient.camera
                            resolved); 0 from an older kiln-players.dll, which has no aim() either */
    uint8_t reserved[2];
    uint64_t scans, entities_read;
    uint64_t reserved2;
    char detail[160];    /* what did not resolve */
} KilnPlayerStateStatus;

/* auto_collect's answer and set_auto_collect's modes (since 1.0) */
enum { KILN_AUTO_COLLECT_ON = 0x01u, KILN_AUTO_COLLECT_HELD = 0x02u };
enum { KILN_AUTO_COLLECT_MODE_OWN = 0, KILN_AUTO_COLLECT_MODE_OFF = 1, KILN_AUTO_COLLECT_MODE_ON = 2 };

/* A creature enemies_near found (since 1.0). */
typedef struct KilnNearEnemy {
    KilnEntity entity;
    uint32_t faction;  /* keen::FactionType */
    KilnVec3 position; /* metres: its origin, at its feet */
    double distance;   /* metres from the player's origin to it, in a straight line */
} KilnNearEnemy;

typedef struct KilnPlayerStateApi {
    KilnServiceHeader header;
    KilnResult(KILN_CALL* status)(KilnPlayerStateStatus* out);
    /* The sources (index 1..KILN_PLAYERSTATE_SOURCES-1) and the names of their values, as this build has them. */
    KilnResult(KILN_CALL* source_info)(uint32_t id, KilnPlayerSourceInfo* out);
    KilnResult(KILN_CALL* enum_entry)(uint32_t id, uint32_t index, uint64_t* value, char* name, uint32_t capacity, uint32_t* name_len);
    /* Reads `count` players into `out` (each with out[i].size set by the caller). One bad entity does not stop the rest:
     * its known stays 0. */
    KilnResult(KILN_CALL* scan)(const KilnEntity* entities, uint32_t count, uint32_t want, KilnPlayerSnapshot* out);
    KilnResult(KILN_CALL* equipment)(KilnEntity entity, KilnPlayerEquipment* out);
    KilnResult(KILN_CALL* equipment_slot_name)(uint32_t index, char* name, uint32_t capacity, uint32_t* name_len);
    KilnResult(KILN_CALL* buffs)(KilnEntity entity, KilnPlayerBuff* out, uint32_t capacity, uint32_t* count);
    /* An item stack in a slot (InventorySlotId as in KilnPlayerAction.used_slot). */
    KilnResult(KILN_CALL* slot_item)(uint64_t slot, uint32_t* item, uint32_t* stack, uint32_t* pide);
    KilnResult(KILN_CALL* item_info)(uint32_t item, KilnPlayerItemInfo* out);
    /* The running sub-sequence's name in the game's data: "UseItem_Food_Buff", "Movement_Tool_HangGlider_Start". */
    KilnResult(KILN_CALL* sequence_name)(uint32_t sequence, uint32_t sub, char* name, uint32_t capacity, uint32_t* name_len);
    /* Stops the sequence the actor runs, the way the game ends one whose keep-alive failed, if it is still this
     * start. Server world, Pre. KILN_ERR_NOT_FOUND: it already moved on. */
    KilnResult(KILN_CALL* cancel_action)(KilnEntity entity, uint32_t sequence, int64_t trigger_time);
    /* Test labs only (environment KILN_PLAYERSTATE_LAB=1, else KILN_ERR_UNAVAILABLE): starts a sequence with a used item
     * in the trigger context, as the game does for a real item use. */
    KilnResult(KILN_CALL* lab_use_item)(KilnEntity entity, uint32_t sequence, uint32_t trigger, uint32_t input, uint64_t slot, uint32_t item);
    /* A joined client's or a host's own player; 0 on a dedicated server, in the menu. Any thread. */
    KilnEntity(KILN_CALL* local_player)(void);
    /* The versioned client actions of this build, 0..n-1; KILN_ERR_NOT_FOUND past the end. */
    KilnResult(KILN_CALL* client_action_info)(uint32_t index, KilnPlayerClientAction* out);
    /* The action's struct as PlayerInput holds it now. */
    KilnResult(KILN_CALL* client_action_bytes)(KilnEntity entity, uint32_t index, void* out, uint32_t capacity, uint32_t* bytes);
    /* Cancels the held action (entity, index): client_action_decide with cancel 1 for its version. KILN_ERR_NOT_FOUND
     * when none is held: a version seen in Pre without a hold has already run. Server world, Pre. */
    KilnResult(KILN_CALL* client_action_cancel)(KilnEntity entity, uint32_t index);

    /* ---- added after the first release: check header.size ----
     * Holding client actions, so a listener can cancel them. Server world, Pre.
     * The game copies a client's input into PlayerInput inside the sim step, after Pre and before any program, so a new
     * version runs in the step it arrives in and Pre never sees one in time. While a hold is on, Kiln checks right
     * before the step's programs: a cancelable action with a new version is held for one step (PlayerInput's copy shows
     * the consumed version, so the game's program sees nothing new) and listed by client_action_held in the next Pre.
     * client_action_decide answers it: run (the game's program runs it in that step, one step late) or cancel (its
     * version is marked consumed: the game skips it as it skips an old version, and it never runs). A held action
     * nobody answers runs. ServerConsumedPlayerInput, which the client gets back, only moves when the game runs an
     * action or Kiln cancels one.
     * hold: the players to hold for, every Pre while a listener wants it. count 0 ends it, and so do 8 steps without a
     * call. KILN_ERR_UNAVAILABLE: the hold point did not resolve on this build (status client_hold 0). */
    KilnResult(KILN_CALL* client_action_hold)(const KilnEntity* entities, uint32_t count);
    /* The held actions not listed before (each out[i].size set by the caller). KILN_ERR_BUFFER_TOO_SMALL: more are
     * left for the next call. */
    KilnResult(KILN_CALL* client_action_held)(KilnPlayerHeldAction* out, uint32_t capacity, uint32_t* count);
    /* cancel 0: let it run; 1: cancel it. KILN_ERR_NOT_FOUND: no such held action (already answered, or the player left). */
    KilnResult(KILN_CALL* client_action_decide)(KilnEntity entity, uint32_t index, uint32_t version, uint32_t cancel);

    /* ---- since 0.2.0-dev.27: check header.size ----
     * The player's camera (KilnPlayerAim). The server world's thread: any player; a joined client's main thread: its
     * own player, from the prediction world. KILN_ERR_NOT_FOUND: no PlayerInput on the entity, or its client has sent
     * no camera yet (the camera still at the world's origin, or a zero orientation). KILN_ERR_UNAVAILABLE: the camera
     * field did not resolve (status aim 0). */
    KilnResult(KILN_CALL* aim)(KilnEntity entity, KilnPlayerAim* out);

    /* ---- since 0.2.0-dev.29: check header.size ----
     * A selective hold (kiln.decisions' typed equipment verdict): `owner`'s lease on the listed players x the listed
     * action indices (client_action_info indices; action_count 0: every action of those players). Renewed every Pre
     * like client_action_hold, and ended by itself after the same 8 steps without a call; entity_count 0 ends it now.
     * One lease per owner (a call replaces the owner's last one); the legacy client_action_hold stays its own wildcard
     * lease beside them. An action is held when any lease covers (player, action), once per (player, action, version),
     * and listed by client_action_held as before: an equipment listener no longer delays unrelated client actions by
     * a step. Since 0.2.0-dev.32.17 there is no Kiln-side cap on owners or the lists beyond the ABI's uint32_t counts.
     * Server world, Pre. KILN_ERR_UNAVAILABLE: the hold point did not resolve on this build (status client_hold 0). */
    KilnResult(KILN_CALL* client_action_interest)(KilnOwner owner, const KilnEntity* entities, uint32_t entity_count,
                                                  const uint32_t* action_indices, uint32_t action_count);

    /* ---- since 0.2.0-dev.32.37: check header.size ----
     * The game's Attributes screen (docs/kiln/services/attributes.md): keen::ecs::NetworkPlayerAttributes, the component
     * the game's program network_player_attributes fills from the player's attribute components once a step (server and
     * host) and replicates to every client: every number of the screen's left panel and its Basics, Damage and Protection
     * tabs. Kiln.Players decodes it by field name (Player.Attributes), so a build that moves a field still reads right.
     * attributes_field: the component's leaf fields on this build, 0..n-1; KILN_ERR_NOT_FOUND past the end,
     * KILN_ERR_UNAVAILABLE when the game's reflection did not resolve. Any thread.
     * attributes_bytes: the component's bytes now. `bytes` = the component's size; KILN_ERR_BUFFER_TOO_SMALL (nothing
     * copied) when it does not fit `capacity`. `world` (optional) = KILN_PLAYERSTATE_SERVER or KILN_PLAYERSTATE_REPLICATED.
     * Threads as scan(): the server world's thread (any player; also a host), a joined client's main thread (the copy the
     * server sent). KILN_ERR_NOT_FOUND: no such component on the entity. */
    KilnResult(KILN_CALL* attributes_field)(uint32_t index, KilnPlayerAttributeField* out);
    KilnResult(KILN_CALL* attributes_bytes)(KilnEntity entity, void* out, uint32_t capacity, uint32_t* bytes, uint32_t* world);
    /* ---- since dev.33: check header.size ----
     * Read-only server input. input_fields is the build's supported field mask (0 when intake is unavailable).
     * The other entries are server world thread only. An expired or unmatched session never returns active fields.
     * A valid sample's pressed/released edges are broadcast for its own step and the following Pre; dedupe by
     * sample_step when reading at more than one phase. Starting or regaining freshness requires each button to be
     * observed up before that button can report held or pressed. */
    uint32_t(KILN_CALL* input_fields)(void);
    KilnResult(KILN_CALL* input_session)(KilnEntity entity, KilnPlayerInputSession* out);
    KilnResult(KILN_CALL* read_input)(const KilnPlayerInputSession* session, KilnPlayerInputSample* out);
    /* ---- since dev.33: check header.size ----
     * Per-slot gear visibility read and tracked write (PlayerState.playerStateMask Hide* bits).
     * gear_visibility: world's thread (server Pre/Post for any player; joined client main thread for local/replicated).
     * set_gear_visibility: server world thread (Pre/Post) only. Writes only the bits selected by `mask` (non-zero
     * subset of KILN_GEAR_SLOT_ALL) to their corresponding state in `hidden`, preserving all unrelated PlayerFlags
     * bits and untouched slots through kiln.world's tracked-write program. Captures the live connection at submit
     * (a non-NULL session must match), compares against the latest server Pre snapshot at apply, then rechecks
     * the live connection at readback. WRITTEN and UNCHANGED describe application only. Require CHECKED and KEPT
     * to confirm the server flags. Neither proves client rendering or persistence. A non-NULL callback runs once
     * in a subsequent server Pre if ticks continue and the caller was not revoked. The optional ticket identifies
     * the underlying write. */
    KilnResult(KILN_CALL* gear_visibility)(KilnEntity entity, KilnPlayerGearVisibility* out);
    KilnResult(KILN_CALL* set_gear_visibility)(KilnOwner owner, KilnEntity entity,
                                               const KilnPlayerInputSession* session,
                                               uint32_t mask, uint32_t hidden,
                                               KilnPlayerGearWriteFn callback, void* user,
                                               uint64_t* ticket);
    /* ---- since 0.2.0-dev.33.4: check header.size ----
     * release_gear_visibility: server world thread (Pre/Post) only. Hands the slots in `mask` (non-zero subset of
     * KILN_GEAR_SLOT_ALL) back to the player's own Hide settings: Kiln stops holding them in the server's copy of those
     * settings (KILN_GEAR_FLAG_HELD), and from the next step the game copies the player's own settings into PlayerState
     * again. Nothing is written now; a slot that is not held is fine (KILN_OK). A non-NULL session must match the live
     * connection (else KILN_ERR_NOT_FOUND, as for a player who is not in game). */
    KilnResult(KILN_CALL* release_gear_visibility)(KilnOwner owner, KilnEntity entity,
                                                   const KilnPlayerInputSession* session, uint32_t mask);
    /* ---- since 1.0: check header.size ----
     * The player's own game option "auto-collect loose loot" (PlayerSettingFlags.AutoCollectLooseLoot), which the client
     * sends with its input and the server's area-loot step reads. Server world thread, outside a program.
     * auto_collect: *out = KILN_AUTO_COLLECT_ON when the server collects for this player, plus KILN_AUTO_COLLECT_HELD
     * when set_auto_collect decides it.
     * set_auto_collect: KILN_AUTO_COLLECT_MODE_OFF / _ON holds the option in the server's copy of the player's settings
     * until _OWN, the player leaving, the world stopping or the calling owner unloading; the player's own menu and saved
     * settings are not touched. The last call decides. A non-NULL session must match the live connection.
     * Both: KILN_ERR_NOT_FOUND for a player who is not in game; KILN_ERR_UNAVAILABLE when this game build lacks the
     * setting (set also when Kiln could not place its hold point). */
    KilnResult(KILN_CALL* auto_collect)(KilnEntity entity, uint32_t* out);
    KilnResult(KILN_CALL* set_auto_collect)(KilnOwner owner, KilnEntity entity, const KilnPlayerInputSession* session,
                                            uint32_t mode);
    /* ---- since 1.0: check header.size ----
     * The glider's updraft on a player. Server world thread, outside a program.
     * *action = 1 while the actor runs the updraft's action; *lifts = how many of the updraft's upward pushes are waiting
     * or running on the character (those the game keeps alive while it hang glides and that go straight up).
     * end != 0 also ends it: the action stops as the game ends one whose keep-alive failed, and those pushes are taken
     * away. The speed the character already has stays. The player's own game follows what the server says.
     * KILN_ERR_NOT_FOUND: no such actor. KILN_ERR_UNAVAILABLE: this build lacks a part it needs. */
    KilnResult(KILN_CALL* updraft)(KilnEntity entity, uint32_t end, uint32_t* lifts, uint32_t* action);
    /* ---- since 1.0: check header.size ----
     * The creatures the game's building cursor calls "enemies nearby", around a player instead of the cursor: the
     * template has Enemy01BehaviorState (every enemy with the game's enemy brain, no game animals and no villagers), the
     * faction is hostile to players, and the origin is less than `reach` metres away along each axis (a box; the game's
     * own reach is 20). Asleep or awake, seen or not. In no particular order.
     * Threads as scan(): the server world's thread (any player), the client world's (its own player and those it has
     * loaded, from the creatures it has loaded). One walk over the world's entities per call: not for every frame.
     * *count = how many there are; KILN_ERR_BUFFER_TOO_SMALL: more than `capacity`, the first `capacity` are written.
     * KILN_ERR_NOT_FOUND: no such entity here. KILN_ERR_UNAVAILABLE: this build lacks a part it needs, or no answer now. */
    KilnResult(KILN_CALL* enemies_near)(KilnEntity player, double reach, KilnNearEnemy* out, uint32_t capacity,
                                        uint32_t* count);
} KilnPlayerStateApi;

#ifdef __cplusplus
}
#endif
#endif
