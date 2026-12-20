/* SPDX-License-Identifier: MIT
 * kiln.labbot v1 (since 0.2.0-dev.32): bot players on dedicated LAB servers, for tests that need a real player in the
 * world (an owner for pets, a tamer, a rider) and no game client.
 *
 * What a bot is: a player the dedicated server itself hosts. The server's own session publishes its machines and players
 * to the GameServer in a double-buffered state; kiln.labbot adds the bot's machine and player to every published
 * buffer, and then sends, inside the GameServer's receive step, what a client would: the Login message (a name and a
 * CharacterId), the character upload of a new character, SystemsReady and GameplayReady, and acknowledgements of the
 * character saves the server sends back. The game's own code does the rest: the player record, the spawn position
 * search, the player entity from the game's player template, user-group rights, saves, logout and removal. So a bot is
 * a real player of the game (Players, CharacterData, chat commands, kiln.net's player records all see it), with these
 * differences from a joined client: it has no network connection (what the server sends it goes nowhere), it never
 * acknowledges replication. A script can teleport it or give it synthetic movement input. Engine facts:
 * docs/re/labbot.md. Lab scripts: tools/labbot (docs: tools/lab/README.md).
 *
 * Lab servers only: every member but status answers KILN_ERR_UNAVAILABLE unless kiln.json's policy is "any" AND
 * kiln.net's lab transport is open (labPort in kiln/config/network.json), the same rule as kiln.repl's loopback harness.
 * Never on a public server: no Steam account, ticket or password is used or needed, so nothing here may run where real
 * players join.
 *
 * Identity: a bot's CharacterId and account id are derived from its name (KilnLabBotJoin.character_id and .account
 * zero), so a bot that joins under the same name in a later server session is the same character on that world
 * (per-character data such as pets carries over), and two names never share one; the same name may join again in the
 * same server session too.
 *
 * Machine indices: the GameServer keeps a machine's sockets until another machine takes its index, and nothing ever
 * acknowledges what the server sent a bot, so a machine index a bot held stays backed up: the next bot there would stay
 * in the game's spawn search (record state 1) for good. Each bot gets a machine index no bot held before in this server
 * session (the highest free one; real clients get the low ones): about 15 joins per server session, less one for each
 * player on it. Then join answers KILN_ERR_NOT_FOUND until the server restarts. On a build whose voxel store keeps room
 * for fewer machines per stored chunk than the session has (server 27054986: 16, so machine index 16 ends the server at
 * the first stored chunk, e.g. a Flame Altar's base), bots take only indices below that room: about 14 joins there.
 * A build whose store shape sigdb does not know keeps kiln.labbot off (status().why says so).
 *
 * The bot's client input (input, since dev.32 labbot-2): what a client sends with every input message and the game's own
 * programs read from PlayerInput: where its camera is and looks (an item use whose spawn starts at the "crosshair", such
 * as a thrown animal bait, starts there) and whether it is ready for gameplay (a use of an item, the game's control
 * programs and the readiness of its actor wait for it). While the bot is in game, kiln.labbot writes the parts set by
 * the script after each GameServer receive. The first accepted drive() switches all those writes to server Pre for
 * the rest of that join, including after a neutral command. See docs/re/labbot.md "Using an item".
 *
 * Call join, leave, input and drive on the tick thread. Join and leave queue work for GameServer receive.
 * status, info, list and drive_sample return snapshots on any thread. */
#ifndef KILN_LABBOT_H
#define KILN_LABBOT_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif

#define KILN_LABBOT_SERVICE "kiln.labbot"
#define KILN_LABBOT_VERSION 1u
#define KILN_LABBOT_MAX 4u /* bots at once */

/* KilnLabBotInfo.phase */
enum {
    KILN_LABBOT_FREE = 0,
    KILN_LABBOT_CONNECTING = 1, /* listed in the session's published state; the login follows */
    KILN_LABBOT_LOGGING_IN = 2, /* the login made the player record; the character upload follows */
    KILN_LABBOT_LOADING = 3,    /* the spawn position search; then SystemsReady and GameplayReady */
    KILN_LABBOT_SPAWNING = 4,   /* the record is in game; the GameServer spawns the player entity */
    KILN_LABBOT_IN_GAME = 5,    /* the player entity exists: entity != 0 */
    KILN_LABBOT_LEAVING = 6,    /* logout: the final save, then the game removes the entity and the record */
    KILN_LABBOT_LEFT = 7,       /* gone (reason says how); the id stays readable until its slot is reused */
    KILN_LABBOT_FAILED = 8,     /* the join failed (reason says where) */
};

/* KilnLabBotJoin.group: which user group of enshrouded_server.json the bot is in (its rights, as a password would pick) */
enum {
    KILN_LABBOT_GROUP_ADMIN = 0,  /* the group with the most rights (canKickBan first): Kiln's Admin commands work */
    KILN_LABBOT_GROUP_LEAST = 1,  /* the group with the fewest rights */
    KILN_LABBOT_GROUP_INDEX = 2,  /* group_index: the n-th entry of userGroups */
};

/* KilnLabBotJoin.flags */
enum {
    KILN_LABBOT_JOIN_KILN_CLIENT = 0x01u, /* the bot counts as a client with Kiln for kiln.net's gate (its Gameplay Ready
                                             is not held for lack of a Kiln frame); a lab peer bound to its slot
                                             (kiln_net.h KILN_NET_SELFTEST_BIND) then speaks Kiln for it */
    /* since 1.0.0 (an older kiln.labbot refuses both with KILN_ERR_INVALID_ARGUMENT). A saved rejoin, as a client with a
     * character file makes one: */
    KILN_LABBOT_JOIN_KEEP_SAVES = 0x02u,  /* the bot keeps, in this server process's memory only, the character saves the
                                             server sends it (each copied from the game's Save2 slot just before the bot
                                             acknowledges it); its final save, once the game took that acknowledgement,
                                             is what a later SAVED_CHARACTER join of the same name uploads. Nothing is
                                             written to disk; everything kept goes when the world stops. */
    KILN_LABBOT_JOIN_SAVED_CHARACTER = 0x04u, /* with KEEP_SAVES: log in as a saved character (the login's new-character
                                             flag 0) and upload the character the last KEEP_SAVES join of this name kept.
                                             The bot's identity is derived from its name (character_id and account must
                                             be zero). Refused unless that join ended with a confirmed final save and no
                                             other join of the character came after it: the join then answers KILN_OK and
                                             the bot is FAILED at once, its reason "saved character refused (missing |
                                             incomplete | stale | refused): ...". Needs characters.server and
                                             qualified/characters.server on a verified build (the Save2 layout and the
                                             character conversion are server characters' own; that transport itself stays
                                             as configured): otherwise KILN_ERR_UNAVAILABLE. */
};

/* leave flags */
enum {
    KILN_LABBOT_LEAVE_DROP = 0x01u, /* as a lost connection: no logout, the game resets the record (no final save) */
};

/* KilnLabBotInput.flags: which parts of the bot's client input a call sets (the others stay as last said) */
enum {
    KILN_LABBOT_INPUT_CAMERA = 0x01u, /* camera_*: the client's camera (PlayerInput.fromClient.camera) */
    KILN_LABBOT_INPUT_READY = 0x02u,  /* ready: the client says it is ready for gameplay (fromClientIsReadyForGameplay) */
};

typedef struct KilnLabBotJoin {
    uint32_t size;            /* sizeof(KilnLabBotJoin) */
    uint32_t flags;           /* KILN_LABBOT_JOIN_* */
    KilnStr name;             /* 1..32 bytes of [A-Za-z0-9 _-.]: the platform name the game, chat and logs show */
    uint8_t character_id[16]; /* zero: derived from name */
    uint64_t account;         /* zero: derived from name */
    uint32_t group;           /* KILN_LABBOT_GROUP_* */
    uint32_t group_index;     /* KILN_LABBOT_GROUP_INDEX: index into the server's userGroups */
} KilnLabBotJoin;

typedef struct KilnLabBotInfo {
    uint32_t size;            /* set by the caller: sizeof(KilnLabBotInfo) */
    uint32_t id;              /* 1.. (never 0); a slot's next bot gets a new id */
    uint32_t phase;           /* KILN_LABBOT_* */
    uint32_t slot;            /* player record slot 0..15 (the entity is slot + 1 on this build) */
    uint32_t machine;         /* the bot's machine handle (what kiln.net calls its peer) */
    uint32_t player;          /* its player (connection) handle: kiln.chat's inject takes it */
    KilnEntity entity;        /* the player entity; 0 until in game */
    uint32_t record_state;    /* the game's record state: 0 free, 1 loading, 2 loaded, 3 in game, 4/5 removing, 6 failed */
    uint32_t permissions;     /* the record's user-group rights (KILN_CHAT_PERM_* bits) */
    uint32_t group;           /* the user-group id the bot joined with */
    uint32_t saves_acked;     /* character saves the bot acknowledged */
    uint64_t account;
    uint8_t character_id[16];
    uint64_t joined_step;     /* server step of the join */
    uint64_t in_game_step;    /* step the entity appeared (0: not yet) */
    char name[40];            /* NUL-terminated */
    char reason[200];         /* the last event; FAILED and LEFT: why */
} KilnLabBotInfo;

typedef struct KilnLabBotStatus {
    uint32_t size;            /* set by the caller: sizeof(KilnLabBotStatus) */
    uint32_t available;       /* 1: bots may join here */
    uint32_t bots;            /* bots not FREE/LEFT/FAILED */
    uint32_t groups;          /* user groups the server has */
    uint64_t publishes;       /* published session states the bots were added to */
    char why[200];            /* available 0: why not */
} KilnLabBotStatus;

/* What the bot's client says in its input (input()). */
typedef struct KilnLabBotInput {
    uint32_t size;               /* sizeof(KilnLabBotInput) */
    uint32_t flags;              /* KILN_LABBOT_INPUT_*: the parts this call sets */
    int64_t camera_position[3];  /* where the camera is: x, y, z in 32.32 fixed point metres (keen::WorldPosition) */
    float camera_orientation[4]; /* where it looks: a quaternion x, y, z, w; the view is it applied to (0, 0, 1) */
    float camera_distance;       /* the camera's boom, metres (0 or more): the game's crosshair point is the camera's
                                    position + its view x distance (a third-person camera sits that far behind it) */
    uint32_t ready;              /* KILN_LABBOT_INPUT_READY: 1 ready for gameplay, 0 not */
} KilnLabBotInput;

/* Canonical held bits for drive(), translated to the game's current input mapping. */
enum {
    KILN_LABBOT_HELD_JUMP = 0x01u,
    KILN_LABBOT_HELD_SPRINT = 0x02u,
    KILN_LABBOT_HELD_SNEAK = 0x04u,
    KILN_LABBOT_HELD_GLIDER = 0x08u,
};

typedef struct KilnLabBotDriveSample {
    uint32_t size;          /* set by the caller */
    uint32_t command;       /* sequence of accepted drive() requests during this join, starting at 1 */
    uint64_t producer_step; /* most recent successful write to this bot's PlayerInput, in server simulation steps */
    uint64_t command_step;  /* first successful write of this command */
} KilnLabBotDriveSample;

typedef struct KilnLabBotApi {
    KilnServiceHeader header; /* { sizeof(KilnLabBotApi), KILN_LABBOT_VERSION } */
    /* Any thread. KILN_OK also when bots are unavailable (out->available 0, out->why). */
    KilnResult(KILN_CALL* status)(KilnLabBotStatus* out);
    /* Starts a bot's join; *out_id names it. Tick thread. KILN_ERR_INVALID_ARGUMENT: a bad name, flags or group, or a
     * name a live bot has (kiln.log says which), SAVED_CHARACTER without KEEP_SAVES or with a character_id or account
     * of its own; KILN_ERR_NOT_FOUND: KILN_LABBOT_MAX bots are live, no free player slot,
     * no free machine index that no bot held in this server session (restart the server), or no such user group;
     * KILN_ERR_UNAVAILABLE: not a lab server, the symbols did not resolve, or no server world runs (and for KEEP_SAVES:
     * the saved-character prerequisites above). The join then goes on by itself; info() shows where it is. */
    KilnResult(KILN_CALL* join)(KilnOwner owner, const KilnLabBotJoin* request, uint32_t* out_id);
    /* Ends the bot's game (KILN_LABBOT_LEAVE_*): a logout unless DROP. Tick thread. KILN_ERR_NOT_FOUND: no such live bot. */
    KilnResult(KILN_CALL* leave)(uint32_t id, uint32_t flags);
    /* Any thread. KILN_ERR_NOT_FOUND: no bot of that id is remembered. */
    KilnResult(KILN_CALL* info)(uint32_t id, KilnLabBotInfo* out);
    /* Every remembered bot (live ones and the last LEFT/FAILED of each slot), newest first; *count = how many there
     * are, also beyond cap. Any thread. */
    KilnResult(KILN_CALL* list)(KilnLabBotInfo* out, uint32_t cap, uint32_t* count);

    /* ---- since dev.32 labbot-2: check header.size ----
     * Sets parts of the bot's client input (KILN_LABBOT_INPUT_*). While in game, the bot writes these after each
     * GameServer receive until drive() takes over, then in server Pre alongside movement. Tick thread.
     * KILN_ERR_INVALID_ARGUMENT: no flags or unknown ones, or a camera whose orientation is no rotation (not finite, or
     * zero) or whose distance is negative or not finite; KILN_ERR_NOT_FOUND: no such live bot; KILN_ERR_UNAVAILABLE: not a
     * lab server, or PlayerInput's client parts did not resolve in the game's reflection (kiln.log says which). */
    KilnResult(KILN_CALL* input)(uint32_t id, const KilnLabBotInput* input);

    /* dev.33. Tick thread. Replaces the synthetic movement axes (local x right and y forward, each in [-1, 1])
     * and complete held mask. The write repeats in server Pre while this bot is in game. (0, 0, 0) releases all.
     * Returns the new command number. UNAVAILABLE when the reflected input layout or Pre hook is missing. */
    KilnResult(KILN_CALL* drive)(uint32_t id, float x, float y, uint32_t held, uint32_t* command);
    /* dev.33. Exact live bot entity and connection. NOT_FOUND until any command was first written, or after leave. Any thread. Source of a returned sample is always synthetic. */
    KilnResult(KILN_CALL* drive_sample)(KilnEntity entity, uint32_t connection, KilnLabBotDriveSample* out);
} KilnLabBotApi;

#ifdef __cplusplus
}
#endif
#ifdef __cplusplus
static_assert(sizeof(KilnLabBotJoin) == 56 && offsetof(KilnLabBotJoin, name) == 8 &&
                  offsetof(KilnLabBotJoin, character_id) == 24 && offsetof(KilnLabBotJoin, account) == 40 &&
                  offsetof(KilnLabBotJoin, group) == 48,
              "KilnLabBotJoin layout");
static_assert(sizeof(KilnLabBotInfo) == 328 && offsetof(KilnLabBotInfo, account) == 48 &&
                  offsetof(KilnLabBotInfo, character_id) == 56 && offsetof(KilnLabBotInfo, joined_step) == 72 &&
                  offsetof(KilnLabBotInfo, name) == 88 && offsetof(KilnLabBotInfo, reason) == 128,
              "KilnLabBotInfo layout");
static_assert(sizeof(KilnLabBotStatus) == 224 && offsetof(KilnLabBotStatus, publishes) == 16 &&
                  offsetof(KilnLabBotStatus, why) == 24,
              "KilnLabBotStatus layout");
static_assert(sizeof(KilnLabBotInput) == 56 && offsetof(KilnLabBotInput, camera_position) == 8 &&
                  offsetof(KilnLabBotInput, camera_orientation) == 32 && offsetof(KilnLabBotInput, camera_distance) == 48 &&
                  offsetof(KilnLabBotInput, ready) == 52,
              "KilnLabBotInput layout");
static_assert(sizeof(KilnLabBotDriveSample) == 24 && offsetof(KilnLabBotDriveSample, producer_step) == 8, "KilnLabBotDriveSample layout");
static_assert(sizeof(KilnLabBotApi) == 72 && offsetof(KilnLabBotApi, input) == 48 &&
                  offsetof(KilnLabBotApi, drive_sample) == 64,
              "KilnLabBotApi layout");
#else
_Static_assert(sizeof(KilnLabBotJoin) == 56, "KilnLabBotJoin layout");
_Static_assert(sizeof(KilnLabBotInfo) == 328, "KilnLabBotInfo layout");
_Static_assert(sizeof(KilnLabBotStatus) == 224, "KilnLabBotStatus layout");
_Static_assert(sizeof(KilnLabBotInput) == 56, "KilnLabBotInput layout");
_Static_assert(sizeof(KilnLabBotDriveSample) == 24, "KilnLabBotDriveSample layout");
_Static_assert(sizeof(KilnLabBotApi) == 72, "KilnLabBotApi layout");
#endif
#endif
