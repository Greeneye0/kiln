/* SPDX-License-Identifier: MIT
 * kiln.characters v1: the game's CharacterId of each connected player, and (since 0.2.0-dev.32.37) its respawn point.
 *
 * A character has a GUID of its own (keen::CharacterId): the header of characterN.ksd, block character_data, the world's
 * known_users, and GameMessageLoginRequest.characterId, which the server keeps in the player record. Evidence and limits:
 * docs/re/characters.md. Usage: docs/kiln/services/character-data.md.
 *
 * Threads: the identity queries work from any thread and read a snapshot of the 16 records taken at the last server-world
 * step (Pre). A snapshot entry stays after the player left, until another connection takes the slot, so a "left" event
 * can still name the character.
 */
#ifndef KILN_CHARACTERS_H
#define KILN_CHARACTERS_H
#include "kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_CHARACTERS_SERVICE "kiln.characters"
#define KILN_CHARACTERS_VERSION 1u

/* KilnCharacterInfo.flags */
enum {
    KILN_CHARACTER_LIVE = 0x01u,      /* the record holds this connection now (not only remembered) */
    KILN_CHARACTER_SIMULATED = 0x02u, /* lab simulation, see simulate() */
};

typedef struct KilnCharacterInfo {
    uint32_t size;    /* set to sizeof(KilnCharacterInfo) before calling */
    uint32_t slot;    /* the game's player slot, 0..15 */
    uint32_t handle;  /* the connection handle (slot | generation << 6); 0 for a simulated entry */
    uint32_t flags;   /* KILN_CHARACTER_* */
    uint64_t account; /* record +0x48: the account key the world's known_users uses */
    uint8_t id[16];   /* the CharacterId, in the save's byte order (.NET: new Guid(bytes)); all zero: unknown */
    /* since 0.2.0-dev.32.37, written when size covers them (an older caller passes KILN_CHARACTER_INFO_V1_SIZE) */
    uint32_t respawn;       /* the character's respawn point: record + (CharacterId offset) + 0x20, keen::UniqueSceneId
                             * (the StoredSceneId of a PlayerSpawnPoint entity; 0: none, the start location) */
    uint32_t respawn_flags; /* KILN_CHARACTER_RESPAWN_READ: respawn was read from the record */
} KilnCharacterInfo;

#define KILN_CHARACTER_INFO_V1_SIZE 40u
enum { KILN_CHARACTER_RESPAWN_READ = 0x01u };

typedef struct KilnCharactersStatus {
    uint32_t size;      /* set to sizeof(KilnCharactersStatus) before calling */
    uint32_t resolved;  /* 1: the record offset was found on this build */
    uint32_t records;   /* 1: kiln.players gave the records at the last scan */
    uint32_t simulated; /* 1: lab simulation on (KILN_CHARACTERS_SIMULATE) */
    uint64_t scans;     /* scans done */
    uint32_t known;     /* slots with a CharacterId in the snapshot */
    uint32_t offset;    /* the record offset of the CharacterId (0x50 on 1287369) */
} KilnCharactersStatus;

/* Private transport for the matching Kiln.Saves service. Every pointer is borrowed for this call only.
 * PlanSpawn has no body. It selects a spawn for the login response and returns one on success.
 * Swap returns the byte count written to replacement (zero refuses the upload). Save returns one on success.
 * Bodies are uncompressed upload streams with expanded S2BH entities. See docs/re/characters.md section 4. */
enum { KILN_CHARACTER_SWAP = 1u, KILN_CHARACTER_SAVE = 2u, KILN_CHARACTER_PLAN_SPAWN = 3u };
typedef struct KilnCharacterExchange {
    uint32_t size;
    uint32_t handle;
    uint64_t account;
    uint8_t id[16];
    KilnStr name;
    const uint8_t* body;
    size_t length;
    uint8_t* replacement;
    size_t capacity;
    uint32_t operation;
    uint32_t final_save;
    uint32_t override_spawn; /* plan or swap output, zero for known_users */
    uint32_t scene;          /* plan or swap output, zero for the default start */
} KilnCharacterExchange;
typedef size_t(KILN_CALL* KilnCharacterDispatch)(KilnCharacterExchange* exchange);

typedef struct KilnCharactersApi {
    KilnServiceHeader header; /* { sizeof(KilnCharactersApi), KILN_CHARACTERS_VERSION } */
    KilnResult(KILN_CALL* status)(KilnCharactersStatus* out);
    /* By connection handle. KILN_ERR_NOT_FOUND: no entry with this handle (never seen, or the slot changed hands). */
    KilnResult(KILN_CALL* by_handle)(uint32_t handle, KilnCharacterInfo* out);
    /* By slot: whatever the slot holds or held last. */
    KilnResult(KILN_CALL* by_slot)(uint32_t slot, KilnCharacterInfo* out);
    /* Lab only (KILN_CHARACTERS_SIMULATE=1, else KILN_ERR_UNAVAILABLE): pretends a slot holds this character, for players
     * replayed by KILN_PLAYERS_SIMULATE, which have no record. id NULL clears it. */
    KilnResult(KILN_CALL* simulate)(uint32_t slot, uint64_t account, const uint8_t* id);
    /* Appended in 0.2.0-dev.32.38. Dedicated startup only. Enable publishes all hooks together for process lifetime. */
    KilnResult(KILN_CALL* availability)(KilnStr* reason, uint32_t* enabled);
    KilnResult(KILN_CALL* enable)(KilnCharacterDispatch dispatch);
} KilnCharactersApi;

#ifdef __cplusplus
}
#endif
#endif
