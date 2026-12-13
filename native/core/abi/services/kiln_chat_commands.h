/* SPDX-License-Identifier: MIT
 * kiln.chat.commands v1 (kiln-core): chat commands that native owners declare. Kiln.Chat reads the table and runs each
 * declared command through its own command system (/help, the command index, the console folder, kilnctl cmd, permission
 * nodes), so a native owner does not claim "/name" lines itself. No registration-count limit. No game memory is read.
 * Set/remove/visit: any thread. Dispatch: the current server world's tick thread only.
 * Strings are UTF-8; borrowed only for the duration of a call. Owner retirement removes its declarations; a fault
 * disables only the registration that faulted. Replacement, removal and owner retirement do not wait for an
 * in-flight dispatch. Keep the old callback and its user data alive until that dispatch returns. For example,
 * remove the registration on the server tick thread outside dispatch before freeing the data.
 * Capability: kiln.chat.commands (both sides).
 */
#ifndef KILN_CHAT_COMMANDS_H
#define KILN_CHAT_COMMANDS_H
#include "../kiln_api.h"
#ifdef __cplusplus
extern "C" {
#endif
#define KILN_CHAT_COMMANDS_SERVICE "kiln.chat.commands"
#define KILN_CHAT_COMMANDS_VERSION 1u

/* KilnChatCommandSpec.flags */
enum {
    KILN_CHAT_COMMAND_PLAYERS = 1u << 0, /* every player may run it; without it, admins only */
};
/* KilnChatCommandRequest.source */
enum {
    KILN_CHAT_COMMAND_SOURCE_CONSOLE = 0, /* the server console, the console folder, kilnctl: always an admin */
    KILN_CHAT_COMMAND_SOURCE_PLAYER = 1,  /* a player in the world: entity and account are the connection's */
    KILN_CHAT_COMMAND_SOURCE_REMOTE = 2,  /* a remote tool (Kiln.Admin and the like), admin as it declared */
};
/* KilnChatCommandReply.kind */
enum {
    KILN_CHAT_COMMAND_REPLY_LINE = 0,    /* one line of output (a newline in text makes more lines) */
    KILN_CHAT_COMMAND_REPLY_DONE = 1,    /* the run ended well (text is ignored) */
    KILN_CHAT_COMMAND_REPLY_REFUSED = 2, /* the owner declined to run it; text says why, the sender is told */
    KILN_CHAT_COMMAND_REPLY_FAILED = 3,  /* it ran and failed; text says why, the sender is told */
};

typedef struct KilnChatCommandSpec {
    uint32_t size, flags;
    KilnStr name;        /* 1..48 ASCII letters/digits/_ . - : (no prefix); names are not case sensitive */
    KilnStr description; /* one line for /help; may be empty */
    KilnStr usage;       /* the arguments for /help ("<mod> <key> <value>"); may be empty */
} KilnChatCommandSpec;
typedef struct KilnChatCommandDeclaration {
    uint32_t size, flags;
    KilnOwner owner;
    KilnStr owner_id, name, description, usage; /* owner_id: the owner's name as the core knows it ("emf:<mod>") */
} KilnChatCommandDeclaration;
typedef struct KilnChatCommandRequest {
    uint32_t size, source; /* KILN_CHAT_COMMAND_SOURCE_* */
    KilnEntity entity;     /* the player's entity; 0 for the console and when unknown */
    uint32_t admin;        /* 1: Kiln's rules count the sender an admin; informational, Kiln has already let it run */
    uint64_t account;      /* the player's account id hash; 0 for the console */
    KilnStr name, args;    /* the declared name; everything after the typed name, as typed (not split) */
} KilnChatCommandRequest;
typedef struct KilnChatCommandReply {
    uint32_t size, kind; /* KILN_CHAT_COMMAND_REPLY_* */
    KilnStr text;
} KilnChatCommandReply;
/* The run's answer path, from Kiln.Chat through dispatch. Tick thread only. Valid until the run's final reply (DONE,
 * REFUSED or FAILED); one final reply ends it and later calls are dropped, as are calls once Kiln.Chat has given up on it
 * (the run timed out or its world stopped). An owner may keep reply and its user pointer past the command function, and
 * answer in a later step. */
typedef void(KILN_CALL* KilnChatCommandReplyFn)(const KilnChatCommandReply* reply, void* user);
/* The owner's command: runs on the tick thread inside dispatch. `user` is the pointer given to set. It answers through
 * reply(reply_user) before it returns or later; a run that never ends is closed by Kiln.Chat after a time. */
typedef void(KILN_CALL* KilnChatCommandFn)(const KilnChatCommandRequest* request, KilnChatCommandReplyFn reply,
                                           void* reply_user, void* user);
typedef void(KILN_CALL* KilnChatCommandVisitFn)(const KilnChatCommandDeclaration* declaration, void* user);
typedef struct KilnChatCommandsApi {
    KilnServiceHeader header;
    /* Add or replace only this owner's command of that name. INVALID_ARGUMENT: null/short spec, bad name/callback/owner,
     * unknown flags. REVOKED: retired owner; INTERNAL: allocation failure. Strings copied before returning. */
    KilnResult(KILN_CALL* set)(KilnOwner owner, const KilnChatCommandSpec* spec, KilnChatCommandFn fn, void* user);
    /* NOT_FOUND: no such command owned by this owner. */
    KilnResult(KILN_CALL* remove)(KilnOwner owner, KilnStr name);
    /* Immutable declaration snapshot in registration order, callbacks outside the registry lock, with its revision
     * (it grows with every set, remove, retirement and fault). revision must be non-null; visit may be null to read the
     * revision alone. Faulted visitor: INTERNAL. */
    KilnResult(KILN_CALL* visit)(KilnChatCommandVisitFn fn, void* user, uint64_t* revision);
    /* Trusted host bridge for Kiln.Chat, not a network endpoint: the sender's identity and rights come from Kiln's own
     * checks, never from a payload. Checks the live owner/name, the current server thread and world, a known source, the
     * reply function. NOT_FOUND: removed/disabled command; WRONG_THREAD / UNAVAILABLE: no server thread/world. The
     * owner's function is guarded: a fault returns INTERNAL and removes only that registration. The owner may answer later
     * (see KilnChatCommandReplyFn); KILN_OK says it was started, not that it has ended. */
    KilnResult(KILN_CALL* dispatch)(KilnOwner owner, KilnStr name, const KilnChatCommandRequest* request,
                                    KilnChatCommandReplyFn reply, void* reply_user);
} KilnChatCommandsApi;
#ifdef __cplusplus
}
static_assert(sizeof(KilnChatCommandSpec) == 56 && sizeof(KilnChatCommandDeclaration) == 80);
static_assert(sizeof(KilnChatCommandRequest) == 56 && sizeof(KilnChatCommandReply) == 24);
static_assert(sizeof(KilnChatCommandsApi) == 40);
#endif
#endif
